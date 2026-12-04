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
    echo [!] src\OpenSSH-Win64.zip not found. Build QueqiaoB.exe once or pass a directory containing sshd.exe.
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

set COMMON=/nologo /platform:anycpu /codepage:65001 /warn:4 /target:exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll
set BASE=src\Common.cs src\AssemblyInfo.cs
echo === build tests ===
"%CSC%" %COMMON% /main:QTest.TestA /out:"%OUT%\TestA.exe" %BASE% src\QueqiaoA.cs tests\TestKit.cs tests\TestA.cs || goto :fail
"%CSC%" %COMMON% /main:QTest.TestB /r:System.ServiceProcess.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /out:"%OUT%\TestB.exe" %BASE% src\QueqiaoB.cs tests\TestKit.cs tests\TestB.cs || goto :fail

set RC=0
echo === TestA: Queqiao A ===
"%OUT%\TestA.exe" "%OSS%" "%SHOTS%" || set RC=1
echo === TestB: Queqiao B ===
"%OUT%\TestB.exe" "%OSS%" "%SHOTS%" || set RC=1
echo === screenshots: %SHOTS% ===
popd
exit /b %RC%

:fail
popd
exit /b 1
