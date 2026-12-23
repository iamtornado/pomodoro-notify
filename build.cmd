@echo off
setlocal
cd /d "%~dp0"
set "FX=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "WINMD=%WINDIR%\System32\WinMetadata"
set "RT=%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\System.Runtime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.dll"
set "WINRTFACADE=%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\System.Runtime.InteropServices.WindowsRuntime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.InteropServices.WindowsRuntime.dll"
if not exist "%FX%\csc.exe" (echo Windows x64 .NET Framework compiler not found. & exit /b 1)
if not exist "%RT%" (echo .NET Framework runtime facade not found. & exit /b 1)
if not exist "%WINRTFACADE%" (echo WindowsRuntime interop facade not found. & exit /b 1)
if not exist out mkdir out
"%FX%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /utf8output /codepage:65001 /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:out\PomodoroNotify.exe "/r:%WINMD%\Windows.UI.winmd" "/r:%WINMD%\Windows.Data.winmd" "/r:%WINMD%\Windows.Foundation.winmd" "/r:%FX%\System.Runtime.WindowsRuntime.dll" "/r:%RT%" "/r:%WINRTFACADE%" src\PomodoroNotify.cs
if errorlevel 1 exit /b %errorlevel%
start "" /wait "%cd%\out\PomodoroNotify.exe" --self-test
if errorlevel 1 exit /b %errorlevel%
echo Build and logic tests passed.
endlocal