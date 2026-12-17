@echo off
rem Queqiao test runner.
rem Compiles the production sources together with the tests and runs them.
rem The integration tests start sshd.exe and run icacls, so use an elevated shell.
rem Usage: tests\run.cmd [dir-containing-sshd.exe] [screenshot-dir]
setlocal
set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe
pushd "%~dp0.."

if "%~1"=="" (
  if not exist src\OpenSSH-Win64.zip (
    echo [!] src\OpenSSH-Win64.zip not found. Pass a directory containing sshd.exe as the first argument.
    popd
    exit /b 1
  )
  rem the archive contains a top-level OpenSSH-Win64 folder
  set OSS=%TEMP%\queqiao_test_openssh\OpenSSH-Win64
  if not exist "%OSS%\sshd.exe" (
    if exist "%TEMP%\queqiao_test_openssh" rmdir /s /q "%TEMP%\queqiao_test_openssh"
    powershell -NoProfile -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::ExtractToDirectory('src\OpenSSH-Win64.zip', $env:TEMP + '\queqiao_test_openssh')"
  )
) else (
  set OSS=%~1
)

set OUT=%TEMP%\queqiao_test_build
if not exist "%OUT%" mkdir "%OUT%"
del /q "%OUT%\*" 2>nul
set SHOTS=%~2
if "%SHOTS%"=="" set SHOTS=%OUT%\shots

rem The test programs carry the same manifest as Queqiao.exe, so they see the same DPI behaviour.
set COMMON=/nologo /platform:anycpu /codepage:65001 /warn:4 /target:exe /win32manifest:src\app.manifest /win32icon:src\Queqiao.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.ServiceProcess.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll
set SOURCES=src\Common.cs src\UiKit.cs src\Firewall.cs src\Program.cs src\TunConfig.cs src\IsolatePolicy.cs src\ProcInfo.cs src\ProcForm.cs src\QueqiaoA.cs src\QueqiaoA.Ui.cs src\QueqiaoA.Extras.cs src\QueqiaoB.cs src\QueqiaoB.Ui.cs src\AssemblyInfo.cs
echo === build tests ===
"%CSC%" %COMMON% /main:QTest.TestShared /out:"%OUT%\TestShared.exe" %SOURCES% tests\TestKit.cs tests\TestShared.cs || goto :fail
"%CSC%" %COMMON% /main:QTest.TestA /out:"%OUT%\TestA.exe" %SOURCES% tests\TestKit.cs tests\TestA.cs || goto :fail
"%CSC%" %COMMON% /main:QTest.TestB /out:"%OUT%\TestB.exe" %SOURCES% tests\TestKit.cs tests\TestB.cs || goto :fail

rem The TUN components are not part of the repository. When package.ps1 has fetched them into
rem vendor\tun, the tests validate the generated configuration with the real engine.
set TUNDIR=
if exist vendor\tun\mihomo.exe set TUNDIR=%~dp0..\vendor\tun

set RC=0
echo === TestShared: pure logic, role selection, firewall rules, DPI ===
"%OUT%\TestShared.exe" "%OSS%" "%SHOTS%" "%TUNDIR%" || set RC=1
echo === TestA: Queqiao A ===
"%OUT%\TestA.exe" "%OSS%" "%SHOTS%" "%TUNDIR%" || set RC=1
echo === TestB: Queqiao B ===
"%OUT%\TestB.exe" "%OSS%" "%SHOTS%" "%TUNDIR%" || set RC=1
echo === screenshots: %SHOTS% ===
popd
exit /b %RC%

:fail
popd
exit /b 1
