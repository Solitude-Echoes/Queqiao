# Build the release package for Queqiao.
#
#   powershell -ExecutionPolicy Bypass -File package.ps1 [-OutDir dist]
#
# Runs build.cmd, makes sure the TUN components are present (fetched from the official releases and
# verified by SHA-256; they live in vendor\tun, which is not committed), then packs the program, the
# manual and the license files into
#   <OutDir>\Queqiao-v<version>-win64.zip
# and writes the archive's own hash next to it:
#   <OutDir>\Queqiao-v<version>-win64.zip.sha256
param(
    [string]$OutDir = 'dist'
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'      # the progress bar makes large downloads crawl

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLower()
}

function Get-Pin([string]$Text, [string]$Name) {
    $m = [regex]::Match($Text, $Name + '\s*=\s*"([0-9A-Za-z.\-]+)"')
    if (-not $m.Success) { throw "src\TunConfig.cs: $Name not found" }
    return $m.Groups[1].Value
}

# Download one official archive into a fresh temporary folder, verify it, and copy one file out of it.
function Import-TunComponent {
    param([string]$Url, [string]$ArchiveSha256, [string]$InnerPath, [string]$Target)
    $dl = Join-Path $env:TEMP ('queqiao_dl_' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $dl -Force | Out-Null
    try {
        $zip = Join-Path $dl 'download.zip'
        Write-Host ('downloading ' + $Url)
        Invoke-WebRequest -Uri $Url -OutFile $zip -UseBasicParsing
        $h = Get-Sha256 $zip
        if ($h -ne $ArchiveSha256) { throw "downloaded archive has SHA-256 $h, expected $ArchiveSha256" }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $x = Join-Path $dl 'extracted'
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $x)
        $src = Join-Path $x $InnerPath
        if (-not (Test-Path -LiteralPath $src)) { throw "the archive does not contain $InnerPath" }
        Copy-Item -LiteralPath $src -Destination $Target -Force
    }
    finally {
        Remove-Item $dl -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $root
try {
    # 1) the version in the package name comes from the assembly file version (e.g. 1.01)
    $m = Select-String -Path src\AssemblyInfo.cs -Pattern 'AssemblyFileVersion\("([0-9]+(\.[0-9]+)*)"'
    if (-not $m) { throw 'AssemblyFileVersion not found in src\AssemblyInfo.cs' }
    $name = 'Queqiao-v' + $m.Matches[0].Groups[1].Value + '-win64'

    # 2) build
    & cmd.exe /c build.cmd
    if ($LASTEXITCODE -ne 0) { throw 'build.cmd failed' }

    # 3) TUN components: bin\mihomo.exe and bin\wintun.dll. The program refuses to run files whose
    #    SHA-256 differs from the pins compiled into it, so the package must carry exactly those.
    $tunCs = [IO.File]::ReadAllText((Join-Path $root 'src\TunConfig.cs'), [Text.Encoding]::UTF8)
    $mihomoVersion = (Get-Pin $tunCs 'MihomoVersion').TrimStart('v')
    $mihomoSha = Get-Pin $tunCs 'MihomoSha256'
    $wintunSha = Get-Pin $tunCs 'WintunSha256'
    $vendor = Join-Path $root 'vendor\tun'
    $mihomoExe = Join-Path $vendor 'mihomo.exe'
    $wintunDll = Join-Path $vendor 'wintun.dll'
    $ok = (Test-Path -LiteralPath $mihomoExe) -and (Test-Path -LiteralPath $wintunDll)
    if ($ok) {
        $ok = ((Get-Sha256 $mihomoExe) -eq $mihomoSha) -and ((Get-Sha256 $wintunDll) -eq $wintunSha)
        if (-not $ok) { Write-Host 'vendor\tun has files that do not match the pins: fetching them again.' }
    }
    if (-not $ok) {
        New-Item -ItemType Directory -Path $vendor -Force | Out-Null
        $asset = 'mihomo-windows-amd64-compatible-v' + $mihomoVersion + '.zip'
        Import-TunComponent `
            -Url ('https://github.com/MetaCubeX/mihomo/releases/download/v' + $mihomoVersion + '/' + $asset) `
            -ArchiveSha256 'ef7dd4dfd66a3c0f89325b6a69a946ca0962f5419c2e35df70d64647cde5dc6a' `
            -InnerPath ($asset -replace '\.zip$', '.exe') `
            -Target $mihomoExe
        Import-TunComponent `
            -Url 'https://www.wintun.net/builds/wintun-0.14.1.zip' `
            -ArchiveSha256 '07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51' `
            -InnerPath 'wintun\bin\amd64\wintun.dll' `
            -Target $wintunDll
    }
    if ((Get-Sha256 $mihomoExe) -ne $mihomoSha) { throw 'vendor\tun\mihomo.exe does not match MihomoSha256 in src\TunConfig.cs' }
    if ((Get-Sha256 $wintunDll) -ne $wintunSha) { throw 'vendor\tun\wintun.dll does not match WintunSha256 in src\TunConfig.cs' }

    # 4) everything that goes into the package must exist
    $payload = @(
        'Queqiao.exe',
        'docs\Queqiao-UserGuide-zh-CN.pdf',
        'README.md',
        'LICENSE',
        'THIRD_PARTY_NOTICES.md',
        'third_party\OpenSSH-Win64\LICENSE.txt',
        'third_party\OpenSSH-Win64\NOTICE.txt',
        'third_party\mihomo\LICENSE',
        'third_party\wintun\LICENSE.txt'
    )
    foreach ($f in $payload) {
        if (-not (Test-Path -LiteralPath $f)) { throw "missing: $f" }
    }

    # 5) stage: one folder inside the archive
    $stage = Join-Path $env:TEMP ('queqiao_pkg_' + [guid]::NewGuid().ToString('N'))
    $folder = Join-Path $stage $name
    try {
        New-Item -ItemType Directory -Path (Join-Path $folder 'bin') -Force | Out-Null
        foreach ($f in $payload) {
            if ($f -ne 'README.md' -and $f -ne 'THIRD_PARTY_NOTICES.md' -and $f -notlike 'third_party\*') {
                Copy-Item -LiteralPath $f -Destination $folder
            }
        }
        Copy-Item -LiteralPath $mihomoExe, $wintunDll -Destination (Join-Path $folder 'bin')
        # license files are renamed so they cannot be mistaken for Queqiao's own
        Copy-Item -LiteralPath 'third_party\OpenSSH-Win64\LICENSE.txt' -Destination (Join-Path $folder 'OpenSSH-Win64-LICENSE.txt')
        Copy-Item -LiteralPath 'third_party\OpenSSH-Win64\NOTICE.txt' -Destination (Join-Path $folder 'OpenSSH-Win64-NOTICE.txt')
        Copy-Item -LiteralPath 'third_party\mihomo\LICENSE' -Destination (Join-Path $folder 'mihomo-LICENSE.txt')
        Copy-Item -LiteralPath 'third_party\wintun\LICENSE.txt' -Destination (Join-Path $folder 'Wintun-LICENSE.txt')

        # README.md and THIRD_PARTY_NOTICES.md link to repository paths. Inside the package the
        # manual and the license files sit next to them, so the links are pointed there; the diagram
        # is not part of the package, so its line is left out.
        $utf8 = New-Object Text.UTF8Encoding($false)
        $text = [IO.File]::ReadAllText((Join-Path $root 'README.md'), [Text.Encoding]::UTF8)
        if (-not $text.Contains('docs/Queqiao-UserGuide-zh-CN.pdf')) { throw 'README.md: link to the manual not found' }
        $text = $text.Replace('docs/Queqiao-UserGuide-zh-CN.pdf', 'Queqiao-UserGuide-zh-CN.pdf')
        if ($text -notmatch '(?m)^<img src="docs/images/') { throw 'README.md: diagram line not found' }
        $text = [regex]::Replace($text, '(?m)^<img src="docs/images/[^\r\n]*\r?\n', '')
        [IO.File]::WriteAllText((Join-Path $folder 'README.md'), $text, $utf8)

        $text = [IO.File]::ReadAllText((Join-Path $root 'THIRD_PARTY_NOTICES.md'), [Text.Encoding]::UTF8)
        $links = @{
            'third_party/OpenSSH-Win64/LICENSE.txt' = 'OpenSSH-Win64-LICENSE.txt'
            'third_party/OpenSSH-Win64/NOTICE.txt' = 'OpenSSH-Win64-NOTICE.txt'
            'third_party/mihomo/LICENSE' = 'mihomo-LICENSE.txt'
            'third_party/wintun/LICENSE.txt' = 'Wintun-LICENSE.txt'
        }
        foreach ($k in $links.Keys) {
            if (-not $text.Contains($k)) { throw "THIRD_PARTY_NOTICES.md: link $k not found" }
            $text = $text.Replace($k, $links[$k])
        }
        [IO.File]::WriteAllText((Join-Path $folder 'THIRD_PARTY_NOTICES.md'), $text, $utf8)

        # Text files always leave with CRLF line endings, whatever the checkout used, so that the
        # package is the same on every machine and opens cleanly in Windows Notepad.
        foreach ($f in 'LICENSE', 'README.md', 'THIRD_PARTY_NOTICES.md') {
            $p = Join-Path $folder $f
            $text = [IO.File]::ReadAllText($p, [Text.Encoding]::UTF8)
            $text = $text -replace "`r?`n", "`r`n"
            [IO.File]::WriteAllText($p, $text, $utf8)
        }

        # 6) checksums of everything in the package
        $sums = Get-ChildItem $folder -File -Recurse | Sort-Object FullName | ForEach-Object {
            '{0}  {1}' -f (Get-Sha256 $_.FullName), ($_.FullName.Substring($folder.Length + 1) -replace '\\', '/')
        }
        Set-Content -Path (Join-Path $folder 'SHA256SUMS.txt') -Value $sums -Encoding ASCII

        # 7) zip + the archive's own hash
        New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
        $zip = Join-Path (Resolve-Path $OutDir).Path ($name + '.zip')
        if (Test-Path $zip) { Remove-Item $zip -Force }
        Add-Type -AssemblyName System.IO.Compression            # ZipArchiveMode, CompressionLevel
        Add-Type -AssemblyName System.IO.Compression.FileSystem  # ZipFile
        # Entries are written one by one: ZipFile.CreateFromDirectory separates them with "\" under
        # Windows PowerShell, and only Windows tools read that as a folder.
        $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
        try {
            $files = Get-ChildItem $folder -File -Recurse | Sort-Object FullName
            foreach ($f in $files) {
                $entry = $name + '/' + ($f.FullName.Substring($folder.Length + 1) -replace '\\', '/')
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
            }
        }
        finally { $archive.Dispose() }
        $hash = Get-Sha256 $zip
        Set-Content -Path ($zip + '.sha256') -Value ($hash + '  ' + $name + '.zip') -Encoding ASCII

        Write-Host ''
        Get-ChildItem $folder -File -Recurse | Sort-Object FullName | ForEach-Object {
            '{0,10:N0}  {1}' -f $_.Length, ($_.FullName.Substring($folder.Length + 1))
        }
        Write-Host ''
        Write-Host ('package : ' + $zip)
        Write-Host ('sha256  : ' + $hash)
    }
    finally {
        if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    }
}
finally {
    Pop-Location
}
