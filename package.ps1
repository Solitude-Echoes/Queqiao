# Build the release package for Queqiao.
#
#   powershell -ExecutionPolicy Bypass -File package.ps1 [-OutDir dist]
#
# Runs build.cmd, then packs the two programs with the manual and the license files into
#   <OutDir>\Queqiao-v<version>-win64.zip
# and writes the archive's own hash next to it:
#   <OutDir>\Queqiao-v<version>-win64.zip.sha256
param(
    [string]$OutDir = 'dist'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $root
try {
    # 1) the version in the package name comes from the assembly file version (e.g. 1.0)
    $m = Select-String -Path src\AssemblyInfo.cs -Pattern 'AssemblyFileVersion\("([0-9]+(\.[0-9]+)*)"'
    if (-not $m) { throw 'AssemblyFileVersion not found in src\AssemblyInfo.cs' }
    $name = 'Queqiao-v' + $m.Matches[0].Groups[1].Value + '-win64'

    # 2) build
    & cmd.exe /c build.cmd
    if ($LASTEXITCODE -ne 0) { throw 'build.cmd failed' }

    # 3) everything that goes into the package must exist
    $payload = @(
        'QueqiaoA.exe',
        'QueqiaoB.exe',
        'docs\Queqiao-UserGuide-zh-CN.pdf',
        'README.md',
        'LICENSE',
        'THIRD_PARTY_NOTICES.md',
        'third_party\OpenSSH-Win64\LICENSE.txt',
        'third_party\OpenSSH-Win64\NOTICE.txt'
    )
    foreach ($f in $payload) {
        if (-not (Test-Path $f)) { throw "missing: $f" }
    }

    # 4) stage: one folder inside the archive
    $stage = Join-Path $env:TEMP ('queqiao_pkg_' + [guid]::NewGuid().ToString('N'))
    $folder = Join-Path $stage $name
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    foreach ($f in $payload) {
        if ($f -ne 'README.md' -and $f -ne 'THIRD_PARTY_NOTICES.md') { Copy-Item $f $folder }
    }
    Rename-Item (Join-Path $folder 'LICENSE.txt') 'OpenSSH-Win64-LICENSE.txt'
    Rename-Item (Join-Path $folder 'NOTICE.txt') 'OpenSSH-Win64-NOTICE.txt'

    # README.md and THIRD_PARTY_NOTICES.md link to repository paths. Inside the package the
    # manual and the OpenSSH license files sit next to them, so the links are pointed there;
    # the diagram is not part of the package, so its line is left out.
    $utf8 = New-Object Text.UTF8Encoding($false)
    $text = [IO.File]::ReadAllText((Join-Path $root 'README.md'), [Text.Encoding]::UTF8)
    if (-not $text.Contains('docs/Queqiao-UserGuide-zh-CN.pdf')) { throw 'README.md: link to the manual not found' }
    $text = $text.Replace('docs/Queqiao-UserGuide-zh-CN.pdf', 'Queqiao-UserGuide-zh-CN.pdf')
    if ($text -notmatch '(?m)^<img src="docs/images/') { throw 'README.md: diagram line not found' }
    $text = [regex]::Replace($text, '(?m)^<img src="docs/images/[^\r\n]*\r?\n', '')
    [IO.File]::WriteAllText((Join-Path $folder 'README.md'), $text, $utf8)

    $text = [IO.File]::ReadAllText((Join-Path $root 'THIRD_PARTY_NOTICES.md'), [Text.Encoding]::UTF8)
    if (-not $text.Contains('third_party/OpenSSH-Win64/LICENSE.txt')) { throw 'THIRD_PARTY_NOTICES.md: license link not found' }
    if (-not $text.Contains('third_party/OpenSSH-Win64/NOTICE.txt')) { throw 'THIRD_PARTY_NOTICES.md: notice link not found' }
    $text = $text.Replace('third_party/OpenSSH-Win64/LICENSE.txt', 'OpenSSH-Win64-LICENSE.txt')
    $text = $text.Replace('third_party/OpenSSH-Win64/NOTICE.txt', 'OpenSSH-Win64-NOTICE.txt')
    [IO.File]::WriteAllText((Join-Path $folder 'THIRD_PARTY_NOTICES.md'), $text, $utf8)

    # Text files always leave with CRLF line endings, whatever the checkout used, so that the
    # package is the same on every machine and opens cleanly in Windows Notepad.
    foreach ($f in 'LICENSE', 'README.md', 'THIRD_PARTY_NOTICES.md') {
        $p = Join-Path $folder $f
        $text = [IO.File]::ReadAllText($p, [Text.Encoding]::UTF8)
        $text = $text -replace "`r?`n", "`r`n"
        [IO.File]::WriteAllText($p, $text, $utf8)
    }

    # 5) checksums of everything in the package
    $sums = Get-ChildItem $folder -File | Sort-Object Name | ForEach-Object {
        '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name
    }
    Set-Content -Path (Join-Path $folder 'SHA256SUMS.txt') -Value $sums -Encoding ASCII

    # 6) zip + the archive's own hash
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
    $zip = Join-Path (Resolve-Path $OutDir).Path ($name + '.zip')
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Add-Type -AssemblyName System.IO.Compression      # ZipArchiveMode, CompressionLevel
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    # Entries are written one by one: ZipFile.CreateFromDirectory separates them with "\" under
    # Windows PowerShell, and only Windows tools read that as a folder.
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        Get-ChildItem $folder -File | Sort-Object Name | ForEach-Object {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $_.FullName, ($name + '/' + $_.Name), [IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally { $archive.Dispose() }
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
    Set-Content -Path ($zip + '.sha256') -Value ($hash + '  ' + $name + '.zip') -Encoding ASCII

    Write-Host ''
    Get-ChildItem $folder -File | Sort-Object Name | ForEach-Object { '{0,10:N0}  {1}' -f $_.Length, $_.Name }
    Remove-Item $stage -Recurse -Force
    Write-Host ''
    Write-Host ('package : ' + $zip)
    Write-Host ('sha256  : ' + $hash)
}
finally {
    Pop-Location
}
