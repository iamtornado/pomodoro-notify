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
[assembly:System.Reflection.AssemblyDescription("通过 Windows 原生通知手动衔接工作和休息")]
[assembly:System.Reflection.AssemblyVersion("1.2.0.0")]
[assembly:System.Reflection.AssemblyFileVersion("1.2.0.0")]

static class App {
    const string Group = "PomodoroNotify";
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

    internal sealed class Cycle {
        internal readonly bool Work;
        internal readonly DateTimeOffset Due;
        internal readonly Guid Token;
        internal Cycle(bool work, DateTimeOffset due) : this(work,due,Guid.NewGuid()) {}
        internal Cycle(bool work, DateTimeOffset due, Guid token) { Work=work; Due=due; Token=token; }
        internal string Serialize() { return (Work?"work":"break")+" "+Due.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture)+" "+Token.ToString("N"); }
        internal static Cycle Parse(string text) {
            var parts = text.Trim().Split(' ');
            Guid token;
            long ticks;
            if (parts.Length != 3 || (parts[0]!="work" && parts[0]!="break") ||
                !long.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out ticks) ||
                ticks<=0 || ticks>=DateTime.MaxValue.Ticks ||
                !Guid.TryParseExact(parts[2],"N",out token)) return null;
            return new Cycle(parts[0]=="work",new DateTimeOffset(ticks,TimeSpan.Zero),token);
        }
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

    static XmlDocument Payload(Mode mode,Cycle c) {
        var xml=new XmlDocument();
        string title=c.Work?"工作时间到":"休息时间到";
        string next=mode.Label(!c.Work);
        if(mode.Demo) title="演示："+title;
        xml.LoadXml("<toast launch='action=view' scenario='reminder'><visual><binding template='ToastGeneric'><text>"+
            title+"</text><text>点击下方按钮继续或结束。关闭通知不会自动进入下一段。</text></binding></visual>"+
            "<actions><action content='"+next+"' arguments='"+ActionArgument("next",c.Token).Replace("&","&amp;")+"' activationType='foreground'/>"+
            "<action content='结束' arguments='"+ActionArgument("stop",c.Token).Replace("&","&amp;")+"' activationType='foreground'/></actions></toast>");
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
        string prefix=mode.Title+" · "+(c.Work?"工作":"休息");
        int seconds=(int)Math.Ceiling(Math.Max(0,Math.Min(mode.Duration(c.Work).TotalSeconds,(c.Due-now).TotalSeconds)));
        if(seconds<=0) return prefix+"时间到，等待选择";
        return prefix+"剩余 "+(seconds/60).ToString("00",CultureInfo.InvariantCulture)+":"+
            (seconds%60).ToString("00",CultureInfo.InvariantCulture);
    }

    static Draw.Icon CreateTrayIcon() {
        using(var bitmap=new Draw.Bitmap(32,32))
        using(var g=Draw.Graphics.FromImage(bitmap))
        using(var fill=new Draw.SolidBrush(Draw.Color.FromArgb(17,112,98)))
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

    static bool AlreadyNotified(Mode mode,string token) {
        try { return File.ReadAllText(mode.NotifiedFile)==token; }
        catch(FileNotFoundException) { return false; }
        catch(DirectoryNotFoundException) { return false; }
    }

    static void NotifyDue(Mode mode,Cycle c,bool replay) {
        string token=c.Token.ToString("N");
        if(!replay && AlreadyNotified(mode,token)) return;
        try {
            var n=Notifier(mode);
            CheckEnabled(n);
            var toast=new ToastNotification(Payload(mode,c)) {
                Tag=token.Substring(0,16),Group=Group
            };
            n.Show(toast);
            AtomicWrite(mode.NotifiedFile,System.Text.Encoding.ASCII.GetBytes(token));
            mode.Log((replay?"reshown ":"notified ")+(c.Work?"work":"break"));
        } catch(Exception e) {
            mode.Log("toast unavailable "+e.GetType().Name+" 0x"+e.HResult.ToString("X8"));
        }
    }

    static int Worker(Mode mode) {
        int rc=0;
        var ui=new Thread(delegate() {
            try {
                WinForms.Application.SetUnhandledExceptionMode(WinForms.UnhandledExceptionMode.ThrowException,true);
                RunTray(mode);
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
            using(var iconAsset=CreateTrayIcon())
            using(var icon=new WinForms.NotifyIcon())
            using(var timer=new WinForms.Timer()) {
                var work=new WinForms.ToolStripMenuItem();
                var rest=new WinForms.ToolStripMenuItem();
                var end=new WinForms.ToolStripMenuItem("结束番茄钟");
                menu.Items.Add(work);
                menu.Items.Add(rest);
                menu.Items.Add(new WinForms.ToolStripSeparator());
                menu.Items.Add(end);
                icon.Icon=iconAsset;
                icon.ContextMenuStrip=menu;
                Cycle selected=null;
                bool retired=false;
                Guid attempted=Guid.Empty;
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
                    string label=TrayText(mode,c,now);
                    if(icon.Text!=label) icon.Text=label;
                    if(!icon.Visible) {
                        icon.Visible=true;
                        mode.Log("tray shown");
                    }
                    if(c.Due<=now && attempted!=c.Token) {
                        attempted=c.Token;
                        Locked(mode,delegate {
                            Cycle latest=Read(mode);
                            if(latest!=null && latest.Token==c.Token && latest.Due<=DateTimeOffset.UtcNow)
                                NotifyDue(mode,latest,false);
                            return 0;
                        });
                    }
                };
                menu.Opening+=delegate(object sender,System.ComponentModel.CancelEventArgs e) {
                    selected=Read(mode);
                    if(selected==null) { e.Cancel=true; return; }
                    var now=DateTimeOffset.UtcNow;
                    bool active=selected.Due>now;
                    work.Text=mode.TrayLabel(true,active && !selected.Work);
                    rest.Text=mode.TrayLabel(false,active && selected.Work);
                    work.Enabled=CanStartFromTray(selected,true,now);
                    rest.Enabled=CanStartFromTray(selected,false,now);
                };
                work.Click+=delegate {
                    if(selected!=null) StartFromTray(mode,selected.Token,true);
                    refresh();
                };
                rest.Click+=delegate {
                    if(selected!=null) StartFromTray(mode,selected.Token,false);
                    refresh();
                };
                end.Click+=delegate {
                    if(selected!=null) Locked(mode,delegate {
                        Cycle latest=Read(mode);
                        if(latest!=null && latest.Token==selected.Token) { Stop(mode); mode.Log("handled stop via tray"); }
                        return 0;
                    });
                    refresh();
                };
                timer.Interval=400;
                timer.Tick+=delegate { refresh(); };
                timer.Start();
                WinForms.Application.Run(context);
            }
        } finally {
            if(lease!=null) { if(first) lease.ReleaseMutex(); lease.Dispose(); }
        }
    }

    static void Begin(Mode mode,bool work,DateTimeOffset now) {
        Begin(mode,new Cycle(work,now.Add(mode.Duration(work))));
    }

    static void Begin(Mode mode,Cycle next) {
        Save(mode,next);
        LaunchWorker(mode);
        mode.Log("started "+(next.Work?"work":"break")+" until "+next.Due.ToString("o"));
    }

    static bool CanStartFromTray(Cycle current,bool work,DateTimeOffset now) {
        return current==null || current.Due<=now || current.Work!=work;
    }

    static Cycle TraySuccessor(Mode mode,Cycle current,Guid selectedToken,bool work,DateTimeOffset now) {
        if(current==null || current.Token!=selectedToken || !CanStartFromTray(current,work,now))
            return null;
        return new Cycle(work,now.Add(mode.Duration(work)));
    }

    static void StartFromTray(Mode mode,Guid selectedToken,bool work) {
        Locked(mode,delegate {
            Cycle next=TraySuccessor(mode,Read(mode),selectedToken,work,DateTimeOffset.UtcNow);
            if(next!=null) {
                // Commit the new token before removing the old reminder. Any button already
                // on its way into the activation callback can no longer change this timer.
                Begin(mode,next);
                try { RemoveHistory(mode); }
                catch(Exception e) { mode.Log("old reminder cleanup failed 0x"+e.HResult.ToString("X8")); }
                mode.Log("handled "+(work?"work":"break")+" via tray");
            }
            return 0;
        });
    }

    static void Open(Mode mode) {
        Cycle c=Read(mode);
        var now=DateTimeOffset.UtcNow;
        if(c==null) { Begin(mode,true,now); return; }
        LaunchWorker(mode);
        if(c.Due<=now) NotifyDue(mode,c,true);
    }


    static string ActionArgument(string command,Guid token) { return "action="+command+"&token="+token.ToString("N"); }

    static bool IsAction(string argument,string command,Guid token) {
        return String.Equals(argument,ActionArgument(command,token),StringComparison.Ordinal) ||
            String.Equals(argument,command+":"+token.ToString("N"),StringComparison.Ordinal);
    }

    static string Resolve(Cycle c,string activation,DateTimeOffset now) {
        if(c==null || String.IsNullOrEmpty(activation) || now<c.Due) return null;
        if(IsAction(activation,"next",c.Token)) return c.Work?"break":"work";
        if(IsAction(activation,"stop",c.Token)) return "stop";
        return null;
    }

    static string IgnoredReason(Cycle c,string arg,DateTimeOffset now) {
        if(String.IsNullOrEmpty(arg) || arg=="body" || arg=="action=view") return "card";
        if(c==null) return "no cycle";
        if(now<c.Due) return "before deadline";
        if(arg.StartsWith("action=next&token=",StringComparison.Ordinal) ||
           arg.StartsWith("action=stop&token=",StringComparison.Ordinal) ||
           arg.StartsWith("next:",StringComparison.Ordinal) ||
           arg.StartsWith("stop:",StringComparison.Ordinal)) return "stale or invalid token";
        return "unrecognized argument";
    }

    static int Click(Mode mode,string id,string argument,string source) {
        if(id!=mode.Id) return 0;
        return Locked(mode,delegate {
            var now=DateTimeOffset.UtcNow;
            Cycle c=Read(mode);
            string action=Resolve(c,argument,now);
            if(action==null) {
                mode.Log("ignored "+source+" activation: "+IgnoredReason(c,argument,now));
                return 0;
            }
            if(action=="stop") Stop(mode);
            else {
                Begin(mode,action=="work",now);
                RemoveHistory(mode);
            }
            mode.Log("handled "+action+" via "+source);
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
        var pending=c!=null && c.Due>DateTimeOffset.UtcNow && HasWorker(mode) ? "yes" : "no";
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
            return String.Equals(path.ToString(),exe,StringComparison.OrdinalIgnoreCase);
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
        using(var finished=new ManualResetEvent(false)) {
            var factory=new Factory(mode,finished);
            Guid clsid=mode.Clsid;
            uint reg;
            IntPtr p=Marshal.GetComInterfaceForObject(factory,typeof(IClassFactory));
            try {
                Marshal.ThrowExceptionForHR(CoRegisterClassObject(ref clsid,p,4,1,out reg));
            } finally { Marshal.Release(p); }
            try {
                if(!finished.WaitOne(TimeSpan.FromSeconds(20))) return 3;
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
            try { return Click(mode,appId,args,"notification"); }
            catch(Exception e) { mode.Log("activation error "+e.GetType().Name+" "+e.Message); return e.HResult; }
            finally { finished.Set(); }
        }
    }

    static void Assert(bool ok,string m) { if (!ok) throw new Exception("Test failed: "+m); }
    static int SelfTest() {
        var now=DateTimeOffset.UtcNow;
        var m=new Mode(false);
        var w=new Cycle(true,now.Add(m.Duration(true)));
        Assert(w.Due-now==TimeSpan.FromMinutes(30),"work=30");
        Assert(m.Duration(false)==TimeSpan.FromMinutes(10),"rest=10");
        Assert(Cycle.Parse(w.Serialize()).Token==w.Token,"state round-trip");
        Assert(Cycle.Parse("bad saved state")==null,"malformed state");
        Assert(Resolve(w,"next:"+w.Token.ToString("N"),now)==null,"early click");
        Assert(Resolve(w,"body",w.Due)==null,"toast body does not advance");
        Assert(Resolve(w,null,w.Due)==null,"no action does not advance");
        Assert(Resolve(w,"next:"+w.Token.ToString("N"),w.Due)=="break","work -> break");
        var b=new Cycle(false,w.Due.Add(m.Duration(false)));
        Assert(Resolve(b,"next:"+w.Token.ToString("N"),b.Due)==null,"stale duplicate");
        Assert(Resolve(b,"next:"+b.Token.ToString("N"),b.Due)=="work","break -> work");
        Assert(Resolve(b,"stop:"+b.Token.ToString("N"),b.Due)=="stop","explicit stop");
        Assert(TrayText(m,w,now)=="番茄钟 · 工作剩余 30:00","work tray initial text");
        Assert(TrayText(m,w,now.AddSeconds(1.1))=="番茄钟 · 工作剩余 29:59","tray decreases");
        Assert(TrayText(m,w,w.Due.AddMilliseconds(-1))=="番茄钟 · 工作剩余 00:01","round up before deadline");
        Assert(TrayText(m,w,w.Due)=="番茄钟 · 工作时间到，等待选择","work waiting text");
        Assert(TrayText(m,b,w.Due)=="番茄钟 · 休息剩余 10:00","break tray initial text");
        Assert(TrayText(m,b,b.Due)=="番茄钟 · 休息时间到，等待选择","break waiting text");
        Assert(TrayText(new Mode(true),w,now).Length<63,"Windows Framework tooltip cap");
        foreach(var phase in new[] { w,b }) {
            var reminder=Payload(m,phase);
            Assert(reminder.SelectNodes("/toast[@scenario='reminder']").Length==1,"persistent Windows reminder");
            Assert(reminder.SelectNodes("/toast/actions/action").Length==2,"reminder has both buttons");
        }
        var stop=ActionArgument("stop",b.Token);
        Assert(Resolve(b,stop,b.Due)=="stop","exact issued notification action");
        Assert(Resolve(b,"action=view",b.Due)==null,"notification card doesn't end");
        Assert(Resolve(b,stop+"&other=1",b.Due)==null,"unexpected URL suffix rejected");
        Assert(Resolve(b,ActionArgument("next",w.Token),b.Due)==null,"old tray or toast cannot advance");
        Assert(Payload(m,b).SelectNodes("/toast/actions/action").Item(1).Attributes.GetNamedItem("arguments").NodeValue.ToString()==stop,"Windows XML button round-trip");

        Assert(Payload(m,w).GetXml().Contains("休息 10 分钟"),"work toast label");
        Assert(Payload(m,b).GetXml().Contains("开始工作 30 分钟"),"break toast label");
        Assert(m.TrayLabel(true,true)=="立即工作 30 分钟","early work menu label");
        Assert(m.TrayLabel(false,true)=="立即休息 10 分钟","early rest menu label");
        Assert(m.TrayLabel(true,false)=="开始工作 30 分钟" && m.TrayLabel(false,false)=="开始休息 10 分钟","waiting menu labels");
        Assert(CanStartFromTray(null,true,now) && CanStartFromTray(null,false,now),"idle menu permits both phases");
        Assert(!CanStartFromTray(w,true,now) && CanStartFromTray(w,false,now),"active work only allows early rest");
        var switchedRest=TraySuccessor(m,w,w.Token,false,now);
        Assert(switchedRest!=null && !switchedRest.Work && switchedRest.Due==now.Add(m.Duration(false)) && switchedRest.Token!=w.Token,"early rest starts full duration with new token");
        Assert(CanStartFromTray(switchedRest,true,now) && !CanStartFromTray(switchedRest,false,now),"active rest only allows early work");
        var switchedWork=TraySuccessor(m,switchedRest,switchedRest.Token,true,now);
        Assert(switchedWork!=null && switchedWork.Work && switchedWork.Due==now.Add(m.Duration(true)) && switchedWork.Token!=switchedRest.Token,"early work starts full duration with new token");
        Assert(TraySuccessor(m,w,w.Token,true,now)==null,"same active phase cannot restart");
        Assert(TraySuccessor(m,switchedRest,w.Token,true,now)==null,"stale menu cannot undo newer timer");
        Assert(TraySuccessor(m,null,w.Token,false,now)==null,"stale menu cannot resurrect stopped timer");
        Assert(CanStartFromTray(w,true,w.Due) && CanStartFromTray(w,false,w.Due),"after expiry can choose either phase");
        Assert(TraySuccessor(m,w,w.Token,true,w.Due).Work,"explicit repeat of completed work");
        Assert(Resolve(switchedRest,ActionArgument("next",w.Token),switchedRest.Due)==null,"old next toast invalid even after new deadline");
        Assert(Resolve(switchedRest,ActionArgument("stop",w.Token),switchedRest.Due)==null,"old stop toast invalid even after new deadline");
        return 0;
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
        void GetArguments(IntPtr b,int n);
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
