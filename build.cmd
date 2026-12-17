@echo off
rem Build Queqiao.exe into the repository root.
rem Needs nothing but the .NET Framework compiler that ships with Windows.
rem
rem The TUN components (bin\mihomo.exe, bin\wintun.dll) are not part of the exe and are not
rem built here: package.ps1 fetches them from the official releases. Without them the program
rem still works; only the TUN process mode is unavailable.
setlocal
set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [!] .NET Framework 4.x compiler not found. Install the .NET Framework 4.x targeting pack.
    exit /b 1
)
pushd "%~dp0"

rem /codepage:65001 - sources are UTF-8 without BOM and contain Chinese strings
set FLAGS=/nologo /target:winexe /platform:anycpu /codepage:65001 /win32manifest:src\app.manifest
set SOURCES=src\Common.cs src\UiKit.cs src\Firewall.cs src\Program.cs src\TunConfig.cs src\IsolatePolicy.cs src\ProcInfo.cs src\ProcForm.cs src\QueqiaoA.cs src\QueqiaoA.Ui.cs src\QueqiaoA.Extras.cs src\QueqiaoB.cs src\QueqiaoB.Ui.cs src\AssemblyInfo.cs

set ICON=
if exist src\Queqiao.ico (
    set ICON=/win32icon:src\Queqiao.ico /resource:src\Queqiao.ico,Queqiao.ico
) else (
    echo     src\Queqiao.ico not found: building without an application icon.
)

set EMBED=
if exist src\OpenSSH-Win64.zip (
    set EMBED=/resource:src\OpenSSH-Win64.zip,OpenSSH-Win64.zip
) else (
    echo     src\OpenSSH-Win64.zip not found: the B role will ask for a local zip instead of using the embedded package.
)

echo Queqiao.exe
"%CSC%" %FLAGS% %ICON% %EMBED% /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.ServiceProcess.dll /out:Queqiao.exe %SOURCES%
if errorlevel 1 goto :fail

echo Done: Queqiao.exe
popd
exit /b 0

:fail
popd
exit /b 1
