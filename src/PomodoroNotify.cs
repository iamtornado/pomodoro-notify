using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;
using Draw = System.Drawing;
using WinForms = System.Windows.Forms;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

[assembly:System.Reflection.AssemblyTitle("番茄钟")]
[assembly:System.Reflection.AssemblyDescription("休息结束后等待回位，并通过 Windows 原生通知提醒")]
[assembly:System.Reflection.AssemblyVersion("1.4.0.0")]
[assembly:System.Reflection.AssemblyFileVersion("1.4.0.0")]

static class App {
    const string Group = "PomodoroNotify";
    // Retain the currently displayed WinRT toast until it is replaced.
    // Both the in-process and COM activation paths share the guarded Click handler.
    static ToastNotification currentToast;
    static Windows.Foundation.TypedEventHandler<ToastNotification,object> currentToastHandler;
    const string RegisterRoot = @"Software\Classes\";
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string CurrentExe { get { return typeof(App).Assembly.Location; } }
    static string StableExe { get { return Path.Combine(Local,"Programs","PomodoroNotify","PomodoroNotify.exe"); } }

    internal sealed class Mode {
        internal readonly bool Demo;
        internal Mode(bool demo) { Demo = demo; }
        internal string Id { get { return Demo ? "Xiaomeng.PomodoroNotify.Demo" : "Xiaomeng.PomodoroNotify"; } }
        internal string Title { get { return Demo ? "番茄钟（演示）" : "番茄钟"; } }
        internal Guid Clsid { get { return new Guid(Demo ? "F7197ADB-035E-4ABB-A0D1-858C4A13DC71" : "9634A4B0-23B7-4D7C-825A-5D92C91C385A"); } }
        internal string Data { get { return Path.Combine(Local,"Xiaomeng","PomodoroNotify",Demo?"demo":"live"); } }
        internal string StateFile { get { return Path.Combine(Data,"cycle.txt"); } }
        internal string NotifiedFile { get { return Path.Combine(Data,"notified.txt"); } }
        internal string Link { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Title+".lnk"); } }
        internal TimeSpan Duration(bool work) { return Demo ? TimeSpan.FromSeconds(8) : TimeSpan.FromMinutes(work?30:10); }
        string DurationLabel(bool work) { return Demo?"8 秒":work?"30 分钟":"10 分钟"; }
        internal string Label(bool work) { return (work?"开始工作 ":"休息 ")+DurationLabel(work); }
        internal TimeSpan ReminderInterval { get { return Demo ? TimeSpan.FromSeconds(8) : TimeSpan.FromMinutes(2); } }
        internal TimeSpan SnoozeLength { get { return Demo ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(5); } }
        internal string SnoozeLabel { get { return Demo ? "延后 5 秒" : "延后 5 分钟"; } }
        internal string TrayLabel(bool work,bool active) {
            return (active?"立即":"开始")+(work?"工作 ":"休息 ")+DurationLabel(work);
        }
        internal string ComKey { get { return RegisterRoot+@"CLSID\"+Clsid.ToString("B"); } }
        internal void Log(string message) {
            try {
                Directory.CreateDirectory(Data);
                string file = Path.Combine(Data,"activity.log");
                if (File.Exists(file) && new FileInfo(file).Length > 131072) File.Delete(file);
                File.AppendAllText(file,DateTimeOffset.Now.ToString("o")+" "+message+Environment.NewLine);
            } catch (IOException) {} catch (UnauthorizedAccessException) {}
        }
    }

    // A deadline and an acknowledgement are different facts. A pending break
    // survives a dismissed/muted toast, a suspended worker and an app restart.
    internal enum Phase { Work, Snoozed, PendingBreak, Rest, Ready, Hold }
    internal sealed class Cycle {
        internal readonly Phase Stage;
        internal readonly DateTimeOffset Due;
        internal readonly Guid Token;
        internal readonly bool Snoozed;
        internal readonly DateTimeOffset? RemindAt;
        internal Cycle(Phase stage,DateTimeOffset due,bool snoozed,DateTimeOffset? remindAt)
            : this(stage,due,Guid.NewGuid(),snoozed,remindAt) {}
        Cycle(Phase stage,DateTimeOffset due,Guid token,bool snoozed,DateTimeOffset? remindAt) {
            Stage=stage; Due=due; Token=token; Snoozed=snoozed; RemindAt=remindAt;
        }
        internal Cycle AfterReminder(Mode mode,DateTimeOffset now,bool submitted) {
            return new Cycle(Stage,Due,Token,Snoozed,(Stage==Phase.PendingBreak || !submitted) ? now.Add(mode.ReminderInterval) : (DateTimeOffset?)null);
        }
        // Keep the Ready token so a Continue Rest click already queued by Windows
        // can still cancel this automatic start. Explicit work gets a new token.
        internal Cycle StartOnReturn(Mode mode,DateTimeOffset now) {
            return new Cycle(Phase.Work,now.Add(mode.Duration(true)),Token,false,null);
        }
        internal string Serialize() {
            return "v2 "+Stage+" "+Ticks(Due)+" "+Token.ToString("N")+" "+(Snoozed?"1":"0")+" "+
                (RemindAt.HasValue?Ticks(RemindAt.Value):"0");
        }
        static string Ticks(DateTimeOffset time) {
            return time.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture);
        }
        static bool TryTime(string text,out DateTimeOffset time) {
            long ticks;
            time=default(DateTimeOffset);
            if(!long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out ticks) ||
                ticks<=0 || ticks>=DateTime.MaxValue.Ticks) return false;
            time=new DateTimeOffset(ticks,TimeSpan.Zero);
            return true;
        }
        internal static Cycle Parse(string text) {
            var parts=text.Trim().Split(' ');
            Guid token;
            DateTimeOffset due;
            if(parts.Length==3 && (parts[0]=="work" || parts[0]=="break") &&
                TryTime(parts[1],out due) && Guid.TryParseExact(parts[2],"N",out token)) {
                // Legacy breaks were always explicitly started. Keep the timing,
                // but invalidate old notification actions when the new phase advances.
                return new Cycle(parts[0]=="work"?Phase.Work:Phase.Rest,due,token,false,null);
            }
            Phase stage;
            DateTimeOffset reminder;
            if(parts.Length!=6 || parts[0]!="v2" ||
                !Enum.TryParse<Phase>(parts[1],out stage) || stage.ToString()!=parts[1] ||
                !TryTime(parts[2],out due) || !Guid.TryParseExact(parts[3],"N",out token) ||
                (parts[4]!="0" && parts[4]!="1") ||
                (parts[5]!="0" && !TryTime(parts[5],out reminder))) return null;
            DateTimeOffset? next=TryTime(parts[5],out reminder)?reminder:(DateTimeOffset?)null;
            if((stage==Phase.PendingBreak && !next.HasValue) ||
                (next.HasValue && stage!=Phase.PendingBreak && stage!=Phase.Ready)) return null;
            return new Cycle(stage,due,token,parts[4]=="1",next);
        }
    }

    static Cycle Advance(Mode mode,Cycle current,DateTimeOffset now) {
        if(current==null || current.Due>now) return current;
        if(current.Stage==Phase.Work || current.Stage==Phase.Snoozed)
            return new Cycle(Phase.PendingBreak,current.Due.Add(mode.Duration(false)),current.Snoozed,now);
        if(current.Stage==Phase.Rest)
            return new Cycle(Phase.Ready,current.Due,current.Snoozed,now);
        return current; // Never turn an unseen break, or 'ready', into work.
    }

    static Cycle OnReturn(Mode mode,Cycle cycle,Guid readyToken,DateTimeOffset now,bool interactive) {
        return interactive && cycle!=null && cycle.Stage==Phase.Ready &&
            cycle.Token==readyToken && cycle.Due<=now ? cycle.StartOnReturn(mode,now) : null;
    }

    static bool NeedsTick(Cycle c,DateTimeOffset now) {
        if(c==null) return false;
        return ((c.Stage==Phase.Work || c.Stage==Phase.Snoozed || c.Stage==Phase.Rest) && c.Due<=now) ||
            (c.RemindAt.HasValue && c.RemindAt.Value<=now);
    }

    [MTAThread] static int Main(string[] args) {
        string arg = args.Length>0 ? args[0].ToLowerInvariant() : "";
        bool demo = arg=="--demo" || arg=="--demo-stop" || arg=="--demo-remove" ||
            arg=="--toast-demo" || arg=="--worker-demo" || arg=="--demo-install" || arg=="--demo-status";
        Mode mode = new Mode(demo);
        try {
            if (arg=="--self-test") return SelfTest();
            if (arg=="--toast" || arg=="--toast-demo") return ServeActivation(mode);
            if (arg=="--worker" || arg=="--worker-demo") return args.Length==1 ? Worker(mode) : 2;
            if (args.Length>1 || (arg!="" && arg!="--demo" && arg!="--install" &&
                arg!="--demo-install" && arg!="--stop" && arg!="--demo-stop" &&
                arg!="--uninstall" && arg!="--demo-remove" &&
                arg!="--status" && arg!="--demo-status")) return 2;

            if (!demo && (arg=="" || arg=="--install") &&
                !String.Equals(CurrentExe,StableExe,StringComparison.OrdinalIgnoreCase)) {
                Directory.CreateDirectory(Path.GetDirectoryName(StableExe));
                if (!File.Exists(StableExe) || !File.ReadAllBytes(CurrentExe).SequenceEqual(File.ReadAllBytes(StableExe))) {
                    byte[] payload = File.ReadAllBytes(CurrentExe);
                    AtomicWrite(StableExe,payload);
                }
                using (var p=Process.Start(new ProcessStartInfo(StableExe,arg){UseShellExecute=false,CreateNoWindow=true})) {
                    if (p==null || !p.WaitForExit(15000)) throw new InvalidOperationException("Cannot start installed timer.");
                    return p.ExitCode;
                }
            }
            return Locked(mode,delegate {
                if (arg=="--status" || arg=="--demo-status") { WriteStatus(mode); return 0; }
                if (arg=="--uninstall" || arg=="--demo-remove") { Remove(mode); return 0; }
                if (arg=="--stop" || arg=="--demo-stop") { Stop(mode); return 0; }
                Register(mode);
                if (arg=="--install" || arg=="--demo-install") return 0;
                Open(mode);
                return 0;
            });
        } catch (Exception e) {
            mode.Log("error "+e.GetType().Name+" 0x"+e.HResult.ToString("X8")+" "+e.Message+" "+e.StackTrace);
            return 1;
        }
    }

    static int Locked(Mode mode, Func<int> function) {
        string sid;
        using (WindowsIdentity id=WindowsIdentity.GetCurrent()) { sid=id.User.Value; }
        using (var gate=new Mutex(false,@"Local\"+mode.Id+"."+sid)) {
            bool entered=false;
            try {
                try { entered=gate.WaitOne(TimeSpan.FromSeconds(10)); }
                catch(AbandonedMutexException) { entered=true; }
                if (!entered) throw new TimeoutException("Timer is already handling another request.");
                return function();
            } finally { if (entered) gate.ReleaseMutex(); }
        }
    }

    static void AtomicWrite(string file,byte[] bytes) {
        string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                f.Write(bytes,0,bytes.Length); f.Flush(true);
            }
            if (File.Exists(file)) File.Replace(tmp,file,null); else File.Move(tmp,file);
        } finally { if(File.Exists(tmp)) File.Delete(tmp); }
    }

    static Cycle Read(Mode mode) {
        try {
            using(var reader=new StreamReader(new FileStream(mode.StateFile,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)))
                return Cycle.Parse(reader.ReadToEnd());
        } catch(FileNotFoundException) {return null;} catch(DirectoryNotFoundException) {return null;}
    }
    static void Save(Mode mode,Cycle cycle) {
        Directory.CreateDirectory(mode.Data);
        AtomicWrite(mode.StateFile,System.Text.Encoding.ASCII.GetBytes(cycle.Serialize()));
    }

    static ToastNotifier Notifier(Mode mode) { return ToastNotificationManager.CreateToastNotifier(mode.Id); }

    static NotificationSetting? GetSetting(ToastNotifier notifier) {
        try { return notifier.Setting; }
        catch(Exception e) { if(unchecked((uint)e.HResult)!=0x80070490U) throw; return null; }
    }
    static void CheckEnabled(ToastNotifier notifier) {
        var setting=GetSetting(notifier);
        if (setting.HasValue && setting.Value!=NotificationSetting.Enabled)
            throw new InvalidOperationException("Windows notifications are not enabled: "+setting);
    }

    static void RemoveHistory(Mode mode) {
        try { ToastNotificationManager.History.RemoveGroup(Group,mode.Id); }
        catch (Exception e) { if(unchecked((uint)e.HResult)!=0x80070490U) throw; }
    }

    static string Button(string label,string command,Guid token) {
        return "<action content='"+label+"' arguments='"+ActionArgument(command,token).Replace("&","&amp;")+
            "' activationType='foreground'/>";
    }

    static XmlDocument Payload(Mode mode,Cycle c,DateTimeOffset now) {
        var xml=new XmlDocument();
        bool pending=c.Stage==Phase.PendingBreak;
        bool started=c.Stage==Phase.Work;
        string title=pending?(c.Due<=now?"请先休息":"工作时间到，该休息了"):
            started?"已开始下一轮工作":"休息时间到";
        string workLabel=mode.Label(true);
        string detail=pending?(c.Due<=now?"这轮休息还没有确认。点「已看到」，从现在开始完整休息。":
            "休息已经开始。没点「已看到」会继续提醒。"):(started?workLabel+"。还想休息，可以点「继续休息」。":"等待回位。按键或点击鼠标后自动开始，也可手动开始。");
        if(mode.Demo) title="演示："+title;
        string actions=pending ? Button("已看到","ack",c.Token) :
            (started?"":Button(workLabel,"work",c.Token))+Button("继续休息","hold",c.Token);
        if(pending && !c.Snoozed) actions+=Button(mode.SnoozeLabel,"snooze",c.Token);
        actions+=Button("结束","stop",c.Token);
        // Break reminders get a single tray-process sound even if the toast
        // isn't displayed. Suppress the duplicate toast audio in that phase.
        xml.LoadXml("<toast launch='action=view' scenario='reminder'><visual><binding template='ToastGeneric'><text>"+
            title+"</text><text>"+detail+"</text></binding></visual><actions>"+actions+"</actions>"+
            (pending?"<audio silent='true'/>":"")+"</toast>");
        return xml;
    }


    static string WorkerKey(Mode mode) { return @"Local\"+mode.Id+".tray"; }

    static bool HasWorker(Mode mode) {
        try { using(var mutex=Mutex.OpenExisting(WorkerKey(mode))) return true; }
        catch(WaitHandleCannotBeOpenedException) { return false; }
    }

    static void LaunchWorker(Mode mode) {
        if(HasWorker(mode)) return;
        using(var p=Process.Start(new ProcessStartInfo(CurrentExe,mode.Demo?"--worker-demo":"--worker"){
            UseShellExecute=false,CreateNoWindow=true
        })) { if(p==null) throw new InvalidOperationException("Cannot start timer."); }
    }

    static string TrayText(Mode mode,Cycle c,DateTimeOffset now) {
        string prefix=mode.Title+" · ";
        if(c.Stage==Phase.Ready) return prefix+"休息结束，等待回位";
        if(c.Stage==Phase.Hold) return prefix+"继续休息，等待手动开始";
        if(c.Stage==Phase.PendingBreak && c.Due<=now) return prefix+"请先休息（未确认）";
        string phase=c.Stage==Phase.Work?"工作":c.Stage==Phase.Snoozed?"已延后":"休息";
        int seconds=(int)Math.Ceiling(Math.Max(0,(c.Due-now).TotalSeconds));
        return prefix+phase+"剩余 "+(seconds/60).ToString("00",CultureInfo.InvariantCulture)+":"+
            (seconds%60).ToString("00",CultureInfo.InvariantCulture)+
            (c.Stage==Phase.PendingBreak?"（未确认）":"");
    }

    static Draw.Icon CreateTrayIcon(Draw.Color color) {
        using(var bitmap=new Draw.Bitmap(32,32))
        using(var g=Draw.Graphics.FromImage(bitmap))
        using(var fill=new Draw.SolidBrush(color))
        using(var pen=new Draw.Pen(Draw.Color.White,2.5f)) {
            g.SmoothingMode=Draw.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(fill,2,2,28,28);
            g.DrawEllipse(pen,7,7,18,18);
            pen.StartCap=pen.EndCap=Draw.Drawing2D.LineCap.Round;
            g.DrawLine(pen,16,11,16,16);
            g.DrawLine(pen,16,16,20,18);
            IntPtr h=bitmap.GetHicon();
            try { using(var icon=Draw.Icon.FromHandle(h)) return (Draw.Icon)icon.Clone(); }
            finally { DestroyIcon(h); }
        }
    }

    static void ClearReminder(Mode mode) {
        try { RemoveHistory(mode); }
        catch(Exception e) { mode.Log("old reminder cleanup failed 0x"+e.HResult.ToString("X8")); }
    }

    static void DetachToast(Mode mode,ToastNotification toast,Windows.Foundation.TypedEventHandler<ToastNotification,object> handler) {
        if(toast!=null && handler!=null) {
            try { toast.Activated-=handler; }
            catch(Exception e) { mode.Log("notification event detach failed 0x"+e.HResult.ToString("X8")); }
        }
    }

    static bool NotifyDue(Mode mode,Cycle c,DateTimeOffset now) {
        if(c.Stage==Phase.PendingBreak) {
            try { System.Media.SystemSounds.Exclamation.Play(); }
            catch(Exception e) { mode.Log("sound unavailable 0x"+e.HResult.ToString("X8")); }
        }
        try {
            var n=Notifier(mode);
            CheckEnabled(n);
            var toast=new ToastNotification(Payload(mode,c,now)) {
                // Reuse one Toast slot on every retry rather than adding entries.
                Tag="timer-current",Group=Group
            };
            // Desktop toasts can deliver activation to the submitting process.
            // Keep the native COM activator for activation after the process exits.
            // Extract only the supplied action, then leave the WinRT callback promptly.
            Windows.Foundation.TypedEventHandler<ToastNotification,object> handler=null;
            try {
                handler=delegate(ToastNotification sender,object args) {
                    var activated=args as ToastActivatedEventArgs;
                    if(activated==null) { mode.Log("notification event without action arguments"); return; }
                    string argument=activated.Arguments;
                    ThreadPool.QueueUserWorkItem(delegate {
                        try { Click(mode,mode.Id,argument,"notification-event"); }
                        catch(Exception e) { mode.Log("notification event error 0x"+e.HResult.ToString("X8")); }
                    });
                };
                toast.Activated+=handler;
            } catch(Exception e) {
                handler=null;
                mode.Log("notification event hook unavailable 0x"+e.HResult.ToString("X8"));
            }
            try { n.Show(toast); }
            catch { DetachToast(mode,toast,handler); throw; }
            DetachToast(mode,currentToast,currentToastHandler);
            currentToast=toast;
            currentToastHandler=handler;
            mode.Log("notification submitted "+c.Stage);
            return true;
        } catch(Exception e) {
            mode.Log("toast unavailable "+e.GetType().Name+" 0x"+e.HResult.ToString("X8"));
            return false;
        }
    }

    static Cycle ProcessTime(Mode mode,DateTimeOffset now) {
        Cycle current=Read(mode);
        Cycle next=Advance(mode,current,now);
        if(next==null) return null;
        if(!Object.ReferenceEquals(current,next)) {
            Save(mode,next);
            ClearReminder(mode);
            mode.Log("advanced "+next.Stage);
        }
        if(next.RemindAt.HasValue && next.RemindAt.Value<=now) {
            // Submission is not acknowledgement. One fresh reminder after a
            // resume; no burst for every elapsed interval while suspended.
            bool submitted=NotifyDue(mode,next,now);
            next=next.AfterReminder(mode,now,submitted);
            Save(mode,next);
        }
        return next;
    }

    static int Worker(Mode mode) {
        int rc=0;
        var ui=new Thread(delegate() {
            try {
                Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(mode.Id));
                WinForms.Application.SetUnhandledExceptionMode(WinForms.UnhandledExceptionMode.ThrowException,true);
                RunTray(mode);
                DetachToast(mode,currentToast,currentToastHandler);
                currentToast=null;
                currentToastHandler=null;
            }
            catch(Exception e) { mode.Log("tray error "+e.GetType().Name+" "+e.Message); rc=1; }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        return rc;
    }

    static void RunTray(Mode mode) {
        bool first;
        Mutex lease=new Mutex(true,WorkerKey(mode),out first);
        try {
            if(!first) return;
            using(var context=new WinForms.ApplicationContext())
            using(var menu=new WinForms.ContextMenuStrip())
            using(var workIcon=CreateTrayIcon(Draw.Color.FromArgb(17,112,98)))
            using(var breakIcon=CreateTrayIcon(Draw.Color.FromArgb(37,99,175)))
            using(var pendingIcon=CreateTrayIcon(Draw.Color.FromArgb(181,87,5)))
            using(var icon=new WinForms.NotifyIcon())
            using(var timer=new WinForms.Timer())
            using(var input=new ReturnInput()) {
                var work=new WinForms.ToolStripMenuItem();
                var rest=new WinForms.ToolStripMenuItem();
                var ack=new WinForms.ToolStripMenuItem("已看到");
                var snooze=new WinForms.ToolStripMenuItem(mode.SnoozeLabel);
                var end=new WinForms.ToolStripMenuItem("结束番茄钟");
                menu.Items.Add(work);
                menu.Items.Add(rest);
                menu.Items.Add(ack);
                menu.Items.Add(snooze);
                menu.Items.Add(new WinForms.ToolStripSeparator());
                menu.Items.Add(end);
                icon.Icon=workIcon;
                icon.ContextMenuStrip=menu;
                Cycle selected=null;
                bool retired=false;
                Action refresh=delegate {
                    if(retired) return;
                    Cycle c=Read(mode);
                    if(c==null) {
                        Locked(mode,delegate {
                            if(Read(mode)!=null) return 0;
                            retired=true;
                            timer.Stop();
                            icon.Visible=false;
                            lease.ReleaseMutex();
                            lease.Dispose();
                            lease=null;
                            context.ExitThread();
                            return 0;
                        });
                        return;
                    }
                    var now=DateTimeOffset.UtcNow;
                    if(NeedsTick(c,now)) Locked(mode,delegate { c=ProcessTime(mode,DateTimeOffset.UtcNow); return 0; });
                    if(c==null) return;
                    input.Arm(c.Stage==Phase.Ready?(Guid?)c.Token:null);
                    Guid signal;
                    if(input.Take(out signal)) Locked(mode,delegate {
                        var at=DateTimeOffset.UtcNow;
                        var next=OnReturn(mode,Read(mode),signal,at,input.Interactive());
                        if(next!=null) {
                            Save(mode,next);
                            ClearReminder(mode);
                            mode.Log("started work after return");
                            NotifyDue(mode,next,at);
                        }
                        c=Read(mode);
                        return 0;
                    });
                    if(c==null) return;
                    input.Arm(c.Stage==Phase.Ready?(Guid?)c.Token:null);
                    string label=TrayText(mode,c,now);
                    if(icon.Text!=label) icon.Text=label;
                    var asset=c.Stage==Phase.Work?workIcon:c.Stage==Phase.Rest || c.Stage==Phase.Ready || c.Stage==Phase.Hold?breakIcon:pendingIcon;
                    if(!Object.ReferenceEquals(icon.Icon,asset)) icon.Icon=asset;
                    if(!icon.Visible) {
                        icon.Visible=true;
                        mode.Log("tray shown");
                    }
                };
                menu.Opening+=delegate(object sender,System.ComponentModel.CancelEventArgs e) {
                    Locked(mode,delegate {
                        selected=ProcessTime(mode,DateTimeOffset.UtcNow);
                        return 0;
                    });
                    if(selected==null) { e.Cancel=true; return; }
                    work.Text=mode.TrayLabel(true,selected.Stage==Phase.Rest);
                    rest.Text=selected.Stage==Phase.PendingBreak?"从现在开始完整休息":mode.TrayLabel(false,selected.Stage==Phase.Work || selected.Stage==Phase.Snoozed);
                    work.Enabled=selected.Stage==Phase.Ready || selected.Stage==Phase.Rest || selected.Stage==Phase.Hold;
                    rest.Enabled=selected.Stage!=Phase.Rest;
                    ack.Visible=selected.Stage==Phase.PendingBreak;
                    snooze.Visible=selected.Stage==Phase.PendingBreak && !selected.Snoozed;
                };
                Action<string> handle=delegate(string command) {
                    if(selected!=null) Click(mode,mode.Id,ActionArgument(command,selected.Token),"tray");
                    refresh();
                };
                work.Click+=delegate { handle("work"); };
                rest.Click+=delegate { handle("rest"); };
                ack.Click+=delegate { handle("ack"); };
                snooze.Click+=delegate { handle("snooze"); };
                end.Click+=delegate { handle("stop"); };
                timer.Interval=400;
                timer.Tick+=delegate { refresh(); };
                timer.Start();
                WinForms.Application.Run(context);
            }
        } finally {
            if(lease!=null) { if(first) lease.ReleaseMutex(); lease.Dispose(); }
        }
    }

    static void Begin(Mode mode,Cycle next) {
        Save(mode,next);
        LaunchWorker(mode);
        mode.Log("started "+next.Stage+" until "+next.Due.ToString("o"));
    }

    static void Open(Mode mode) {
        Cycle c=Read(mode);
        var now=DateTimeOffset.UtcNow;
        if(c==null) { Begin(mode,new Cycle(Phase.Work,now.Add(mode.Duration(true)),false,null)); return; }
        LaunchWorker(mode);
        if(NeedsTick(c,now)) ProcessTime(mode,now);
    }

    static string ActionArgument(string command,Guid token) { return "action="+command+"&token="+token.ToString("N"); }

    static bool IsAction(string argument,string command,Guid token) {
        return String.Equals(argument,ActionArgument(command,token),StringComparison.Ordinal);
    }

    static Cycle Successor(Mode mode,Cycle phase,string action,DateTimeOffset now,bool tray) {
        if(phase==null) return null;
        if(IsAction(action,"ack",phase.Token) && phase.Stage==Phase.PendingBreak) {
            // Keep the automatic countdown for prompt acknowledgement. If the
            // first alert was missed, offer the full break from this moment.
            var due=phase.Due-now<=mode.Duration(false)-mode.ReminderInterval ? now.Add(mode.Duration(false)) : phase.Due;
            return new Cycle(Phase.Rest,due,phase.Snoozed,null);
        }
        if(IsAction(action,"snooze",phase.Token) && phase.Stage==Phase.PendingBreak && !phase.Snoozed)
            return new Cycle(Phase.Snoozed,now.Add(mode.SnoozeLength),true,null);
        if(IsAction(action,"hold",phase.Token) && (phase.Stage==Phase.Ready || phase.Stage==Phase.Work))
            return new Cycle(Phase.Hold,now,false,null);
        if(IsAction(action,"work",phase.Token) && (phase.Stage==Phase.Ready || phase.Stage==Phase.Hold ||
            (tray && phase.Stage==Phase.Rest)))
            return new Cycle(Phase.Work,now.Add(mode.Duration(true)),false,null);
        if(tray && IsAction(action,"rest",phase.Token) && phase.Stage!=Phase.Rest)
            return new Cycle(Phase.Rest,now.Add(mode.Duration(false)),phase.Snoozed,null);
        return null;
    }

    static int Click(Mode mode,string id,string argument,string source) {
        if(id!=mode.Id) { mode.Log("ignored activation app ID mismatch via "+source); return 0; }
        mode.Log("received action via "+source);
        return Locked(mode,delegate {
            var now=DateTimeOffset.UtcNow;
            Cycle c=Read(mode);
            bool tray=source=="tray";
            if(c!=null && IsAction(argument,"stop",c.Token) &&
                (tray || c.Stage==Phase.PendingBreak || c.Stage==Phase.Ready || c.Stage==Phase.Work)) {
                Stop(mode);
                mode.Log("handled stop via "+source);
                return 0;
            }
            // Apply a stage transition before evaluating a late/stale command.
            // An acknowledgement after the pending deadline still applies:
            // PendingBreak deliberately doesn't advance merely with time.
            if(c!=null && !Object.ReferenceEquals(Advance(mode,c,now),c))
                c=ProcessTime(mode,now);
            Cycle next=Successor(mode,c,argument,now,tray);
            if(next==null) { mode.Log("ignored inactive or stale action via "+source); return 0; }
            Begin(mode,next);
            ClearReminder(mode);
            mode.Log("handled "+next.Stage+" via "+source);
            return 0;
        });
    }


    static void Stop(Mode mode) {
        if (File.Exists(mode.StateFile)) File.Delete(mode.StateFile);
        if (File.Exists(mode.NotifiedFile)) File.Delete(mode.NotifiedFile);
        RemoveHistory(mode);
        mode.Log("stopped");
    }

    static void WriteStatus(Mode mode) {
        Directory.CreateDirectory(mode.Data);
        var n=Notifier(mode);
        Cycle c=Read(mode);
        var pending=c!=null && HasWorker(mode) ? "yes" : "no";
        string visible="";
        try { visible=String.Join(",",ToastNotificationManager.History.GetHistory(mode.Id).Where(x=>x.Group==Group).Select(x=>x.Tag)); }
        catch (Exception e) { if(unchecked((uint)e.HResult)!=0x80070490U) throw; }
        string text="setting="+(GetSetting(n).HasValue ? GetSetting(n).ToString() : "unregistered")+"\ncycle="+(c==null?"none":c.Serialize())+
            "\npending="+pending+"\nhistory="+visible+"\n";
        File.WriteAllText(Path.Combine(mode.Data,"status.txt"),text);
    }

    static void Register(Mode mode) {
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(mode.Id));
        using (var com=Registry.CurrentUser.CreateSubKey(mode.ComKey+@"\LocalServer32")) {
            com.SetValue(null,"\""+CurrentExe+"\" "+(mode.Demo?"--toast-demo":"--toast"),RegistryValueKind.String);
            com.SetValue("ServerExecutable",CurrentExe,RegistryValueKind.String);
        }
        using (var k=Registry.CurrentUser.CreateSubKey(RegisterRoot+@"AppUserModelId\"+mode.Id)) {
            k.SetValue("DisplayName",mode.Title,RegistryValueKind.String);
            k.SetValue("CustomActivator",mode.Clsid.ToString("B"),RegistryValueKind.String);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(mode.Link));
        if (HasShortcut(mode,CurrentExe)) return;
        var native = (IShellLinkW)new ShellLink();
        try {
            native.SetPath(CurrentExe);
            native.SetArguments(mode.Demo?"--demo":"");
            native.SetWorkingDirectory(Path.GetDirectoryName(CurrentExe));
            native.SetDescription(mode.Title);
            var store = (IPropertyStore)native;
            SetProperty(store,5,mode.Id);
            SetProperty(store,26,mode.Clsid);
            store.Commit();
            ((IPersistFile)native).Save(mode.Link,true);
            SHChangeNotify(0x00002000,0x0005,mode.Link,IntPtr.Zero);
        } finally { Marshal.FinalReleaseComObject(native); }
    }

    static bool HasShortcut(Mode mode,string exe) {
        if (!File.Exists(mode.Link)) return false;
        var native=(IShellLinkW)new ShellLink();
        try {
            ((IPersistFile)native).Load(mode.Link,0);
            var path=new System.Text.StringBuilder(32768);
            native.GetPath(path,path.Capacity,IntPtr.Zero,0);
            var arguments=new System.Text.StringBuilder(1024);
            native.GetArguments(arguments,arguments.Capacity);
            if(!String.Equals(path.ToString(),exe,StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(arguments.ToString(),mode.Demo?"--demo":"",StringComparison.Ordinal)) return false;
            // A shortcut from an older run can have the correct executable but
            // stale AUMID or activator properties. Repair only our own shortcut.
            var store=(IPropertyStore)native;
            var idKey=new PROPERTYKEY(5);
            PROPVARIANT id;
            store.GetValue(ref idKey,out id);
            try {
                if(id.vt!=31 || id.pointer==IntPtr.Zero ||
                    !String.Equals(Marshal.PtrToStringUni(id.pointer),mode.Id,StringComparison.Ordinal)) return false;
            } finally { PropVariantClear(ref id); }
            var clsidKey=new PROPERTYKEY(26);
            PROPVARIANT clsid;
            store.GetValue(ref clsidKey,out clsid);
            try {
                return clsid.vt==72 && clsid.pointer!=IntPtr.Zero &&
                    (Guid)Marshal.PtrToStructure(clsid.pointer,typeof(Guid))==mode.Clsid;
            } finally { PropVariantClear(ref clsid); }
        } catch(COMException) { return false; }
        finally { Marshal.FinalReleaseComObject(native); }
    }

    static void Remove(Mode mode) {
        try { Stop(mode); } catch(COMException) {} catch(UnauthorizedAccessException) {}
        if (File.Exists(mode.Link)) File.Delete(mode.Link);
        Registry.CurrentUser.DeleteSubKeyTree(mode.ComKey,false);
        Registry.CurrentUser.DeleteSubKeyTree(RegisterRoot+@"AppUserModelId\"+mode.Id,false);
        mode.Log("removed registration");
    }

    static int ServeActivation(Mode mode) {
        mode.Log("COM activator started");
        using(var finished=new ManualResetEvent(false)) {
            var factory=new Factory(mode,finished);
            Guid clsid=mode.Clsid;
            uint reg;
            IntPtr p=Marshal.GetComInterfaceForObject(factory,typeof(IClassFactory));
            try {
                Marshal.ThrowExceptionForHR(CoRegisterClassObject(ref clsid,p,4,1,out reg));
            } finally { Marshal.Release(p); }
            try {
                if(!finished.WaitOne(TimeSpan.FromSeconds(20))) { mode.Log("COM activator timed out without callback"); return 3; }
                Thread.Sleep(150);
                return 0;
            } finally { CoRevokeClassObject(reg); GC.KeepAlive(factory); }
        }
    }

    [ComVisible(true),ClassInterface(ClassInterfaceType.None)]
    internal sealed class Factory : IClassFactory {
        readonly Mode mode; readonly ManualResetEvent finished;
        internal Factory(Mode mode,ManualResetEvent finished) { this.mode=mode; this.finished=finished; }
        public int CreateInstance(IntPtr outer,ref Guid iid,out IntPtr value) {
            value=IntPtr.Zero;
            if(outer!=IntPtr.Zero) return unchecked((int)0x80040110);
            var callback=new Activation(mode,finished);
            IntPtr p=Marshal.GetIUnknownForObject(callback);
            try { return Marshal.QueryInterface(p,ref iid,out value); }
            finally { Marshal.Release(p); }
        }
        public int LockServer(bool value) { return 0; }
    }

    [ComVisible(true),ClassInterface(ClassInterfaceType.None)]
    internal sealed class Activation : IActivation {
        readonly Mode mode; readonly ManualResetEvent finished;
        internal Activation(Mode mode,ManualResetEvent finished) { this.mode=mode; this.finished=finished; }
        public int Activate(string appId,string args,IntPtr userInput,uint count) {
            mode.Log("COM notification callback received");
            try { return Click(mode,appId,args,"notification"); }
            catch(Exception e) { mode.Log("activation error "+e.GetType().Name+" "+e.Message); return e.HResult; }
            finally { finished.Set(); }
        }
    }

    static void Assert(bool ok,string m) { if (!ok) throw new Exception("Test failed: "+m); }
    static int SelfTest() {
        var m=new Mode(false);
        var now=new DateTimeOffset(2026,12,17,10,0,0,TimeSpan.Zero);
        var work=new Cycle(Phase.Work,now.Add(m.Duration(true)),false,null);
        Assert(work.Due-now==TimeSpan.FromMinutes(30),"work=30");
        Assert(m.Duration(false)==TimeSpan.FromMinutes(10),"rest=10");
        Assert(m.ReminderInterval==TimeSpan.FromMinutes(2),"reminder=2");
        Assert(m.SnoozeLength==TimeSpan.FromMinutes(5),"snooze=5");
        Assert(Cycle.Parse(work.Serialize()).Token==work.Token,"state round-trip");
        Assert(Cycle.Parse("bad saved state")==null,"malformed state");
        Assert(Cycle.Parse("break "+work.Due.UtcDateTime.Ticks+" "+work.Token.ToString("N")).Stage==Phase.Rest,"legacy explicit break");
        Assert(Cycle.Parse(work.Serialize().Replace(" Work "," 0 "))==null,"reject numeric phase");
        Assert(Object.ReferenceEquals(Advance(m,work,work.Due.AddMilliseconds(-1)),work),"before deadline stays working");
        Assert(TrayText(m,work,now)=="番茄钟 · 工作剩余 30:00","work tray initial");
        Assert(TrayText(m,work,now.AddSeconds(1.1))=="番茄钟 · 工作剩余 29:59","work tray decreases");

        var due=work.Due;
        var pending=Advance(m,work,due);
        Assert(pending.Stage==Phase.PendingBreak && pending.Due==due.AddMinutes(10) && pending.Token!=work.Token,"automatic break");
        Assert(NeedsTick(pending,due),"first notice due");
        var afterFail=pending.AfterReminder(m,due,false);
        var afterSuccess=pending.AfterReminder(m,due,true);
        Assert(afterFail.Serialize()==afterSuccess.Serialize(),"toast failure and success are both unacknowledged");
        Assert(afterFail.RemindAt.Value==due.AddMinutes(2) && afterFail.Token==pending.Token,"retry unchanged token and interval");
        Assert(!NeedsTick(afterFail,due.AddSeconds(119)) && NeedsTick(afterFail,due.AddMinutes(2)),"no rapid repeat");
        var wake=due.AddHours(2);
        var reboot=Cycle.Parse(afterFail.Serialize());
        Assert(Advance(m,reboot,wake).Stage==Phase.PendingBreak && NeedsTick(reboot,wake),"unseen break survives restart and wake");
        Assert(TrayText(m,reboot,wake).Contains("请先休息"),"tray tells user when missed");
        Assert(!NeedsTick(reboot.AfterReminder(m,wake,true),wake),"one wake reminder, no catch-up burst");
        Assert(Successor(m,reboot,ActionArgument("work",reboot.Token),wake,true)==null,"unseen break does not allow work");
        Assert(Successor(m,reboot,ActionArgument("ack",work.Token),wake,false)==null,"stale action rejected");
        Assert(Successor(m,reboot,"action=view",wake,false)==null,"card click not acknowledgement");
        Assert(Successor(m,reboot,ActionArgument("ack",reboot.Token)+"&extra=1",wake,false)==null,"malformed action rejected");

        var rest=Successor(m,pending,ActionArgument("ack",pending.Token),due.AddSeconds(30),false);
        Assert(rest.Stage==Phase.Rest && rest.Due==pending.Due && !rest.RemindAt.HasValue,"prompt acknowledgement stops reminders and retains countdown");
        Assert(Successor(m,rest,ActionArgument("ack",pending.Token),due.AddSeconds(31),false)==null,"duplicate delivery through WinRT and COM cannot acknowledge a later stage");
        var late=Successor(m,reboot,ActionArgument("ack",reboot.Token),wake,false);
        Assert(late.Stage==Phase.Rest && late.Due==wake.AddMinutes(10),"late acknowledgement gets ten actual minutes");
        var delayed=Successor(m,pending,ActionArgument("ack",pending.Token),due.AddMinutes(3),false);
        Assert(delayed.Due==due.AddMinutes(13),"late but unexpired acknowledgement gets full rest");
        Assert(Successor(m,rest,ActionArgument("work",rest.Token),due,false)==null,"rest cannot start work from toast prematurely");
        Assert(Successor(m,rest,ActionArgument("work",rest.Token),due,true).Stage==Phase.Work,"explicit early tray shortcut still starts work");
        Assert(Successor(m,work,ActionArgument("rest",work.Token),now,true).Due==now.AddMinutes(10),"explicit early rest stays available");

        var snoozed=Successor(m,pending,ActionArgument("snooze",pending.Token),due,false);
        Assert(snoozed.Stage==Phase.Snoozed && snoozed.Snoozed && snoozed.Due==due.AddMinutes(5) && !snoozed.RemindAt.HasValue,"one five minute deferral");
        var rearmed=Advance(m,Cycle.Parse(snoozed.Serialize()),snoozed.Due);
        Assert(rearmed.Snoozed && rearmed.Stage==Phase.PendingBreak && NeedsTick(rearmed,snoozed.Due),"reminds after a persisted deferral");
        Assert(Successor(m,rearmed,ActionArgument("snooze",rearmed.Token),snoozed.Due,false)==null,"no second deferral");
        Assert(!Payload(m,rearmed,snoozed.Due).GetXml().Contains("延后 5 分钟"),"no second deferral button");

        var ready=Advance(m,late,late.Due);
        Assert(ready.Stage==Phase.Ready && !Object.ReferenceEquals(late,ready),"acknowledged rest can end");
        Assert(Object.ReferenceEquals(Advance(m,ready,ready.Due.AddDays(1)),ready),"work does not start on its own");
        Assert(ready.AfterReminder(m,late.Due,true).RemindAt==null,"successful rest-end toast is one-shot");
        Assert(ready.AfterReminder(m,late.Due,false).RemindAt.Value==late.Due.AddMinutes(2),"failed rest-end toast can retry");
        var next=Successor(m,ready,ActionArgument("work",ready.Token),ready.Due,false);
        Assert(next.Stage==Phase.Work && !next.Snoozed && next.Due==ready.Due.AddMinutes(30),"explicit work begins a new cycle");
        Assert(Successor(m,ready,ActionArgument("work",late.Token),ready.Due,false)==null,"previous phase actions stay stale");

        Assert(ReturnInput.Intent(1,0,true) && !ReturnInput.Intent(1,1,true),"key down only");
        Assert(ReturnInput.Intent(0,0x0002,true) && ReturnInput.Intent(0,0x0200,true) && ReturnInput.Intent(0,0x0080,true),"button release");
        Assert(!ReturnInput.Intent(0,0,true) && !ReturnInput.Intent(0,0x0400,true) &&
            !ReturnInput.Intent(0,0x0001,true),"movement, scroll and button down ignored");
        Assert(!ReturnInput.Intent(1,0,false) && !ReturnInput.Intent(2,2,true),"no device and non-keyboard HID ignored");
        Assert(OnReturn(m,late,late.Token,late.Due,true)==null &&
            OnReturn(m,reboot,reboot.Token,wake,true)==null,"never bypass actual or unconfirmed rest");
        Assert(OnReturn(m,ready,ready.Token,ready.Due.AddTicks(-1),true)==null &&
            OnReturn(m,ready,ready.Token,ready.Due,false)==null &&
            OnReturn(m,ready,late.Token,ready.Due,true)==null,"early, locked/suspended or stale input ignored");
        var resumed=OnReturn(m,ready,ready.Token,ready.Due.AddMinutes(12),true);
        Assert(resumed.Stage==Phase.Work && resumed.Due==ready.Due.AddMinutes(42),"fresh 30 minutes after real return");
        Assert(OnReturn(m,resumed,ready.Token,ready.Due.AddMinutes(13),true)==null,"never extend repeatedly");
        var hold=Successor(m,ready,ActionArgument("hold",ready.Token),ready.Due,false);
        Assert(Cycle.Parse(hold.Serialize()).Stage==Phase.Hold &&
            Advance(m,hold,wake)==hold && OnReturn(m,hold,hold.Token,wake,true)==null,"continue rest waits indefinitely");
        Assert(Successor(m,hold,ActionArgument("work",hold.Token),wake,true).Stage==Phase.Work,"manual start after hold");
        Assert(Successor(m,resumed,ActionArgument("hold",ready.Token),ready.Due.AddMinutes(12),false).Stage==Phase.Hold,
            "continue rest still works if its click triggered auto-start");
        Assert(Successor(m,next,ActionArgument("hold",ready.Token),ready.Due,false)==null,"old hold cannot cancel explicit work");
        Assert(Payload(m,resumed,ready.Due.AddMinutes(12)).GetXml().Contains("继续休息"),"automatic work notification has override");

        var pendingXml=Payload(m,pending,due);
        Assert(pendingXml.SelectNodes("/toast[@scenario='reminder']").Length==1,"native reminder");
        Assert(pendingXml.SelectNodes("/toast/actions/action").Length==3,"acknowledge, snooze and stop");
        Assert(pendingXml.SelectNodes("/toast/actions/action").Item(0).Attributes.GetNamedItem("arguments").NodeValue.ToString()==ActionArgument("ack",pending.Token),"Windows XML click round-trip");
        Assert(Payload(m,reboot,wake).GetXml().Contains("请先休息"),"notification acknowledges late state");
        Assert(Payload(m,ready,ready.Due).GetXml().Contains("开始工作 30 分钟"),"ready notification has explicit start");
        Assert(TrayText(new Mode(true),pending,wake).Length<63,"tooltip within Windows limit");
        return 0;
    }

    // Raw Input is registered only for Ready in the interactive session. Do not
    // read or retain key codes, text, pointer position, or anything about the
    // foreground window. No hooks, injected input, or input history.
    sealed class ReturnInput : WinForms.NativeWindow, IDisposable {
        const int InputMessage=0x00ff, SessionChange=0x02b1, PowerBroadcast=0x0218;
        const uint InputSink=0x100, RemoveDevice=1, RawData=0x10000003;
        const uint MouseUp=0x02aa; // left, right, middle and both auxiliary buttons
        static readonly uint HeaderBytes=(uint)(8+2*IntPtr.Size);
        readonly IntPtr buffer=Marshal.AllocHGlobal(128);
        bool sessionRegistered, registered, locked, suspended;
        Guid? token, candidate;
        uint armedAt;
        internal ReturnInput() {
            try {
                CreateHandle(new WinForms.CreateParams());
                sessionRegistered=WTSRegisterSessionNotification(Handle,0);
            } catch(System.ComponentModel.Win32Exception) { /* manual start remains available */ }
        }
        internal bool Interactive() {
            if(!sessionRegistered || locked || suspended) return false;
            var desktop=OpenInputDesktop(0,false,1); // DESKTOP_READOBJECTS
            if(desktop==IntPtr.Zero) return false;
            try {
                var name=new System.Text.StringBuilder(64);
                uint bytes;
                return GetUserObjectInformation(desktop,2,name,128,out bytes) &&
                    String.Equals(name.ToString(),"Default",StringComparison.OrdinalIgnoreCase);
            } finally { CloseDesktop(desktop); }
        }
        RawDevice[] Devices(uint flags,IntPtr hwnd) {
            return new[] {
                new RawDevice { Page=1,Usage=2,Flags=flags,Window=hwnd },
                new RawDevice { Page=1,Usage=6,Flags=flags,Window=hwnd }
            };
        }
        internal void Arm(Guid? ready) {
            if(ready.HasValue && registered && token==ready) return;
            if(registered) {
                RegisterRawInputDevices(Devices(RemoveDevice,IntPtr.Zero),2,(uint)Marshal.SizeOf(typeof(RawDevice)));
                registered=false;
            }
            token=null;
            candidate=null;
            if(ready.HasValue && Interactive()) {
                registered=RegisterRawInputDevices(Devices(InputSink,Handle),2,(uint)Marshal.SizeOf(typeof(RawDevice)));
                if(registered) { token=ready; armedAt=GetTickCount(); }
            }
        }
        internal bool Take(out Guid ready) {
            ready=candidate.GetValueOrDefault();
            bool had=candidate.HasValue;
            candidate=null;
            return had;
        }
        internal static bool Intent(int type,uint flags,bool hasDevice) {
            return hasDevice && (type==1?(flags&1)==0:type==0 && (flags&MouseUp)!=0);
        }
        protected override void WndProc(ref WinForms.Message m) {
            if(m.Msg==SessionChange) {
                long change=m.WParam.ToInt64();
                if(change==2 || change==4 || change==6 || change==7) { locked=true; Arm(null); }
                if(change==1 || change==3 || change==5 || change==8) { Arm(null); locked=false; }
            } else if(m.Msg==PowerBroadcast) {
                long change=m.WParam.ToInt64();
                if(change==4) { suspended=true; Arm(null); }
                if(change==7 || change==18) { Arm(null); suspended=false; }
            } else if(m.Msg==InputMessage && token.HasValue && !candidate.HasValue &&
                unchecked((int)((uint)GetMessageTime()-armedAt))>0) {
                uint n=128;
                uint size=GetRawInputData(m.LParam,RawData,buffer,ref n,HeaderBytes);
                if(size>=HeaderBytes+8 && size<=128) {
                    int type=Marshal.ReadInt32(buffer,0);
                    bool hasDevice=Marshal.ReadIntPtr(buffer,8)!=IntPtr.Zero;
                    if((type==0 || type==1) &&
                        Intent(type,(ushort)Marshal.ReadInt16(buffer,(int)HeaderBytes+(type==0?4:2)),hasDevice) &&
                        Interactive()) candidate=token;
                }
            }
            base.WndProc(ref m);
        }
        public void Dispose() {
            Arm(null);
            if(sessionRegistered) WTSUnRegisterSessionNotification(Handle);
            if(Handle!=IntPtr.Zero) DestroyHandle();
            Marshal.FreeHGlobal(buffer);
        }
        [StructLayout(LayoutKind.Sequential)]
        struct RawDevice { public ushort Page,Usage; public uint Flags; public IntPtr Window; }
        [DllImport("user32.dll",SetLastError=true)] static extern bool RegisterRawInputDevices(
            [In] RawDevice[] devices,uint count,uint size);
        [DllImport("user32.dll",SetLastError=true)] static extern uint GetRawInputData(
            IntPtr input,uint command,IntPtr data,ref uint count,uint headerSize);
        [DllImport("user32.dll")] static extern int GetMessageTime();
        [DllImport("kernel32.dll")] static extern uint GetTickCount();
        [DllImport("user32.dll",SetLastError=true)] static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool GetUserObjectInformation(
            IntPtr handle,int index,System.Text.StringBuilder name,uint length,out uint needed);
        [DllImport("wtsapi32.dll",SetLastError=true)] static extern bool WTSRegisterSessionNotification(IntPtr window,uint flags);
        [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(IntPtr window);
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern int SetCurrentProcessExplicitAppUserModelID(string id);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern void SHChangeNotify(uint eventId,uint flags,string item1,IntPtr item2);
    [DllImport("ole32.dll")] static extern int CoRegisterClassObject(ref Guid clsid,IntPtr factory,uint context,uint flags,out uint cookie);
    [DllImport("ole32.dll")] static extern int CoRevokeClassObject(uint cookie);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT value);
    [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY {
        public Guid fmtid; public uint pid;
        public PROPERTYKEY(uint pid) { fmtid=new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"); this.pid=pid; }
    }
    [StructLayout(LayoutKind.Explicit,Size=24)] struct PROPVARIANT {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointer;
    }
    static void SetProperty(IPropertyStore store,uint pid,object value) {
        var key=new PROPERTYKEY(pid);
        var v=new PROPVARIANT();
        if(value is Guid) {
            v.vt=72; v.pointer=Marshal.AllocCoTaskMem(16);
            Marshal.StructureToPtr((Guid)value,v.pointer,false);
        } else {
            v.vt=31; v.pointer=Marshal.StringToCoTaskMemUni((string)value);
        }
        try { store.SetValue(ref key,ref v); }
        finally { PropVariantClear(ref v); }
    }

    [ComImport,Guid("00021401-0000-0000-C000-000000000046")] class ShellLink {}
    [ComImport,Guid("000214F9-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW {
        void GetPath([Out,MarshalAs(UnmanagedType.LPWStr)]System.Text.StringBuilder path,int max,IntPtr data,uint flags);
        void GetIDList(out IntPtr list); void SetIDList(IntPtr list);
        void GetDescription(IntPtr b,int n);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)]string x);
        void GetWorkingDirectory(IntPtr b,int n);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)]string x);
        void GetArguments([Out,MarshalAs(UnmanagedType.LPWStr)]System.Text.StringBuilder b,int n);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)]string x);
        void GetHotkey(out short key); void SetHotkey(short key);
        void GetShowCmd(out int cmd); void SetShowCmd(int cmd);
        void GetIconLocation(IntPtr b,int n,out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)]string x,int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)]string x,uint reserved);
        void Resolve(IntPtr w,uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)]string x);
    }
    [ComImport,Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore {
        void GetCount(out uint count); void GetAt(uint i,out PROPERTYKEY key);
        void GetValue(ref PROPERTYKEY key,out PROPVARIANT value);
        void SetValue(ref PROPERTYKEY key,ref PROPVARIANT value); void Commit();
    }
}
[ComImport,Guid("00000001-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IClassFactory {
    [PreserveSig] int CreateInstance(IntPtr outer,ref Guid iid,out IntPtr value);
    [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)]bool value);
}
[ComImport,Guid("53E31837-6600-4A81-9395-75CFFE746F94"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivation {
    [PreserveSig] int Activate([MarshalAs(UnmanagedType.LPWStr)]string appId,
        [MarshalAs(UnmanagedType.LPWStr)]string args,IntPtr userInput,uint count);
}
