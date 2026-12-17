@echo off
rem Queqiao real-environment test runner. Run from an elevated shell.
rem Unlike tests\run.cmd this one really changes the system: it creates the QueqiaoTun adapter (installing the
rem Wintun driver on first use), takes over the default route and name resolution while TUN runs, and
rem adds and removes firewall rules. Everything it adds is removed again when it finishes.
rem Usage: tests\run_real.cmd [repo-root]
setlocal
set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe
pushd "%~dp0.."
set ROOT=%CD%
if not "%~1"=="" set ROOT=%~1

rem the OpenSSH test server comes from the archive bundled in the product, same as tests\run.cmd
if not exist src\OpenSSH-Win64.zip (
  echo [!] src\OpenSSH-Win64.zip not found.
  popd
  exit /b 1
)
set OSS=%TEMP%\queqiao_test_openssh\OpenSSH-Win64
if not exist "%OSS%\sshd.exe" (
  if exist "%TEMP%\queqiao_test_openssh" rmdir /s /q "%TEMP%\queqiao_test_openssh"
  powershell -NoProfile -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::ExtractToDirectory('src\OpenSSH-Win64.zip', $env:TEMP + '\queqiao_test_openssh')"
)

set OUT=%TEMP%\queqiao_real_build
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%OUT%"

rem The test program carries the same manifest as Queqiao.exe, so it sees the same DPI behaviour.
set COMMON=/nologo /platform:anycpu /codepage:65001 /warn:4 /target:exe /win32manifest:src\app.manifest /win32icon:src\Queqiao.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.ServiceProcess.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll
set SOURCES=src\Common.cs src\UiKit.cs src\Firewall.cs src\Program.cs src\TunConfig.cs src\IsolatePolicy.cs src\ProcInfo.cs src\ProcForm.cs src\QueqiaoA.cs src\QueqiaoA.Ui.cs src\QueqiaoA.Extras.cs src\QueqiaoB.cs src\QueqiaoB.Ui.cs src\AssemblyInfo.cs
echo === build TestReal ===
"%CSC%" %COMMON% /main:QTest.TestReal /out:"%OUT%\TestReal.exe" %SOURCES% tests\TestKit.cs tests\TestReal.cs || goto :fail

rem The TUN components are not part of the repository. package.ps1 fetches them into vendor\tun.
set TUNDIR=
if exist vendor\tun\mihomo.exe set TUNDIR=%CD%\vendor\tun
if "%TUNDIR%"=="" echo [!] vendor\tun\mihomo.exe not found: the TUN section will be skipped.

echo === TestReal: real TUN, real isolation, real firewall rules ===
"%OUT%\TestReal.exe" "%OSS%" "%TUNDIR%" "%ROOT%"
set RC=%ERRORLEVEL%
popd
exit /b %RC%

:fail
popd
exit /b 1
