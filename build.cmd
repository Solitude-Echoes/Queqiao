@echo off
rem Build QueqiaoA.exe and QueqiaoB.exe into the repository root.
rem Needs nothing but the .NET Framework compiler that ships with Windows.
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
set BASE=src\Common.cs src\AssemblyInfo.cs

echo [1/2] QueqiaoA.exe
"%CSC%" %FLAGS% /out:QueqiaoA.exe %BASE% src\QueqiaoA.cs
if errorlevel 1 goto :fail

echo [2/2] QueqiaoB.exe
set EMBED=
if exist src\OpenSSH-Win64.zip (
    set EMBED=/resource:src\OpenSSH-Win64.zip,OpenSSH-Win64.zip
) else (
    echo     src\OpenSSH-Win64.zip not found: QueqiaoB will ask for a local zip instead of using the embedded package.
)
"%CSC%" %FLAGS% %EMBED% /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.ServiceProcess.dll /out:QueqiaoB.exe %BASE% src\QueqiaoB.cs
if errorlevel 1 goto :fail

echo Done: QueqiaoA.exe, QueqiaoB.exe
popd
exit /b 0

:fail
popd
exit /b 1
