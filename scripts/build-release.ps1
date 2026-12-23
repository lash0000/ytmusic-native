# Builds a release: self-contained publish, the Inno Setup installer and a portable zip, into .\dist.
#   .\scripts\build-release.ps1 -Version 1.2.3
# Needs Inno Setup 6 (ISCC.exe) on PATH or in its default install folder. CI runs this same script.
# Optional Authenticode signing (removes the "Unknown publisher" / SmartScreen warning once it has reputation):
#   SIGN_PFX_PATH=<path to .pfx> SIGN_PFX_PASSWORD=<password>
#   or SIGN_PFX_BASE64=<base64 .pfx> SIGN_PFX_PASSWORD=<password> (CI secrets).
param(
    [string]$Version = '1.0.0'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$publish = Join-Path $root 'publish'
$dist = Join-Path $root 'dist'

function Find-SignTool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $bins = @(
        "${env:ProgramFiles(x86)}\Windows Kits\10\bin",
        "$env:ProgramFiles\Windows Kits\10\bin"
    ) | Where-Object { Test-Path $_ }
    foreach ($bin in $bins) {
        $found = Get-ChildItem $bin -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\' } |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    return $null
}

$signPfx = $env:SIGN_PFX_PATH
$signPassword = $env:SIGN_PFX_PASSWORD
$tempPfx = $null
if (-not $signPfx -and $env:SIGN_PFX_BASE64) {
    $tempPfx = Join-Path ([System.IO.Path]::GetTempPath()) ('ytmusic-sign-' + [guid]::NewGuid().ToString('N') + '.pfx')
    [System.IO.File]::WriteAllBytes($tempPfx, [Convert]::FromBase64String($env:SIGN_PFX_BASE64))
    $signPfx = $tempPfx
}
$signTool = if ($signPfx) { Find-SignTool } else { $null }
if ($signPfx -and -not $signTool) { throw 'signtool.exe (Windows SDK) not found; needed when SIGN_PFX_PATH or SIGN_PFX_BASE64 is set' }
if (-not $signPfx) {
    Write-Warning 'No code-signing certificate set (SIGN_PFX_PATH / SIGN_PFX_BASE64): the build stays unsigned and SmartScreen will warn about it.'
}

function Sign-File([string]$Path) {
    if (-not $signPfx) { return }
    $signArgs = @('sign', '/fd', 'SHA256', '/f', $signPfx, '/tr', 'http://timestamp.digicert.com', '/td', 'SHA256')
    if ($signPassword) { $signArgs += @('/p', $signPassword) }
    $signArgs += $Path
    & $signTool @signArgs
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for $Path" }
}

try {
    & (Join-Path $PSScriptRoot 'fetch-deps.ps1')

    Remove-Item $publish, $dist -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $dist | Out-Null

    # Self-contained, so the installer works on a machine without the .NET runtime.
    dotnet publish (Join-Path $root 'src\YouTubeMusicNative\YouTubeMusicNative.csproj') -c Release -r win-x64 --self-contained true `
        -p:Version=$Version -p:DebugType=none -p:DebugSymbols=false -o $publish
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

    Sign-File (Join-Path $publish 'YouTubeMusicNative.exe')

    $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
    if (-not $iscc) {
        $iscc = @(
            "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
            "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        ) | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found. Install it from https://jrsoftware.org/isdl.php' }

    & $iscc /Q "/DAppVersion=$Version" "/DSourceDir=$publish" "/O$dist" (Join-Path $root 'installer\YouTubeMusicNative.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }

    Sign-File (Join-Path $dist "YouTubeMusicNative-$Version-setup.exe")

    Compress-Archive -Path (Join-Path $publish '*') -DestinationPath (Join-Path $dist "YouTubeMusicNative-$Version-win-x64-portable.zip") -CompressionLevel Optimal

    Get-ChildItem $dist | ForEach-Object { '{0,-45} {1,8:N1} MB' -f $_.Name, ($_.Length / 1MB) }
}
finally {
    if ($tempPfx) { Remove-Item $tempPfx -Force -ErrorAction SilentlyContinue }
}
