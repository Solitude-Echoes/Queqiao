@echo off
rem Generate the manual's screenshots with the production sources and fictitious sample data.
rem Nothing on the system is touched (network adapters are faked, external commands are no-ops).
rem Usage: tools\make_screenshots.cmd [output-dir]      (default: docs\images in the repository)
setlocal
set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe
set OUT=%TEMP%\queqiao_screenshot_tool
if not exist "%OUT%" mkdir "%OUT%"
pushd "%~dp0.."

set SOURCES=src\Common.cs src\UiKit.cs src\Firewall.cs src\Program.cs src\TunConfig.cs src\IsolatePolicy.cs src\ProcInfo.cs src\ProcForm.cs src\QueqiaoA.cs src\QueqiaoA.Ui.cs src\QueqiaoA.Extras.cs src\QueqiaoB.cs src\QueqiaoB.Ui.cs src\AssemblyInfo.cs
"%CSC%" /nologo /platform:anycpu /codepage:65001 /target:exe /main:Queqiao.Tools.Screenshots /win32icon:src\Queqiao.ico /out:"%OUT%\Screenshots.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.ServiceProcess.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll %SOURCES% tools\Screenshots.cs
if errorlevel 1 goto :fail

set OUTDIR=%~1
if "%OUTDIR%"=="" set OUTDIR=%~dp0..\docs\images
"%OUT%\Screenshots.exe" "%OUTDIR%"
set RC=%ERRORLEVEL%
popd
exit /b %RC%

:fail
popd
exit /b 1
