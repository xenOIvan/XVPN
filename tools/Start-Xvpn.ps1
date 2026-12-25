# Windows PowerShell 5.1 or later. Run from a checkout you trust.
[CmdletBinding()]
param([switch]$NoLaunch, [switch]$Rebuild)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path -Parent $PSScriptRoot
$setup = Join-Path $root 'runtime\setup'
$publish = Join-Path $root 'dist\XVPN'
$exe = Join-Path $publish 'XVPN.exe'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Get-XvpnArchive([string]$Uri, [string]$Algorithm, [string]$Expected) {
    $file = Join-Path $setup ([IO.Path]::GetFileName($Uri))
    if (Test-Path -LiteralPath $file -PathType Leaf) {
        if ((Get-FileHash -LiteralPath $file -Algorithm $Algorithm).Hash -eq $Expected) { return $file }
        throw "Unexpected checksum. Remove the damaged archive and retry: $file"
    }
    $temp = "$file.$([guid]::NewGuid().ToString('N')).part"
    try {
        Write-Host "Downloading $Uri"
        Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $temp -TimeoutSec 900
        if ((Get-FileHash -LiteralPath $temp -Algorithm $Algorithm).Hash -ne $Expected) {
            throw "Checksum mismatch for $Uri. Download rejected."
        }
        [IO.File]::Move($temp, $file)
        return $file
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
    }
}

function Initialize-XvpnEngine {
    # Install only these entries, keeping all existing local files.
    $files = @{
        'xray.exe' = 'xray\xray.exe'
        'wintun.dll' = 'xray\wintun.dll'
        'geoip.dat' = 'geoip.dat'
        'geosite.dat' = 'geosite.dat'
    }
    $bin = Join-Path $root 'runtime\bin'
    $missing = @($files.Values | Where-Object { !(Test-Path -LiteralPath (Join-Path $bin $_) -PathType Leaf) })
    if (!$missing.Count) { return }
    $archive = Get-XvpnArchive 'https://github.com/XTLS/Xray-core/releases/download/v26.12.22/Xray-windows-64.zip' SHA256 '911102b2e68f91e38c44a54081657c25c586a1f4119a809b68e24c2e382a369d'
    [IO.Directory]::CreateDirectory((Join-Path $bin 'xray')) | Out-Null
    $files['LICENSE'] = 'xray\LICENSE'
    $files['LICENSE-Wintun'] = 'xray\LICENSE-Wintun'
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($name in $files.Keys) {
            $destination = Join-Path $bin $files[$name]
            if (Test-Path -LiteralPath $destination -PathType Leaf) { continue }
            $temp = "$destination.$([guid]::NewGuid().ToString('N')).part"
            try {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($name), $temp)
                [IO.File]::Move($temp, $destination)
            } finally {
                if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
            }
        }
    } finally { $zip.Dispose() }
}

function Test-XvpnWebView {
    $id = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
    foreach ($key in @("HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\$id",
                        "HKCU:\Software\Microsoft\EdgeUpdate\Clients\$id")) {
        $version = Get-ItemPropertyValue -LiteralPath $key -Name pv -ErrorAction SilentlyContinue
        if ($version -and $version -ne '0.0.0.0') { return $true }
    }
    return $false
}

function Initialize-XvpnWebView {
    if (Test-XvpnWebView) { return }
    Write-Host 'Installing Microsoft Edge WebView2 Runtime for the desktop interface.'
    $installer = Join-Path $setup 'MicrosoftEdgeWebview2Setup.exe'
    Invoke-WebRequest -UseBasicParsing -Uri 'https://go.microsoft.com/fwlink/p/?LinkId=2124703' -OutFile $installer -TimeoutSec 120
    $signature = Get-AuthenticodeSignature -LiteralPath $installer
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '^CN=Microsoft Corporation,') {
        throw 'WebView2 installer signature did not validate. Setup stopped.'
    }
    $process = Start-Process -FilePath $installer -ArgumentList '/silent','/install' -WindowStyle Hidden -Wait -PassThru
    if (!(Test-XvpnWebView)) { throw "Install Microsoft Edge WebView2 Runtime and retry. Setup exit code $($process.ExitCode)." }
}

function Publish-Xvpn {
    $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    $extra = @()
    if (!(Test-Path -LiteralPath $dotnet) -or
        !((& $dotnet --list-sdks) -match '^10\.0\.\d+ ') -or
        !((& $dotnet --list-runtimes) -match '^Microsoft\.WindowsDesktop\.App 10\.0\.')) {
        $sdk = Join-Path $setup 'sdk-10.0.405'
        $dotnet = Join-Path $sdk 'dotnet.exe'
        if (!(Test-Path -LiteralPath $dotnet)) {
            $archive = Get-XvpnArchive 'https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip' SHA512 '0f6f74b00a3a610520f722ae54ef00fdd5039df797eae23f42ed705a0d7d156759ca4aedbf888f5039d60d75e9a547e330e03e3f73a567a06c519fb09237c282'
            Write-Host 'Extracting .NET SDK for this checkout.'
            # Windows PowerShell's ZIP API fails on long SDK paths in nested checkouts.
            $staging = Join-Path $setup ([IO.Path]::GetRandomFileName())
            [IO.Directory]::CreateDirectory($staging) | Out-Null
            & "$env:SystemRoot\System32\tar.exe" -xf $archive -C $staging
            if ($LASTEXITCODE -ne 0) { throw 'SDK extraction failed. Retry from a shorter checkout path.' }
            [IO.Directory]::Move($staging, $sdk)
        }
        # The published EXE can locate this runtime on a subsequent direct launch.
        $extra = @('-p:AppHostRelativeDotNet=..\..\runtime\setup\sdk-10.0.405')
    }
    Write-Host 'Building XVPN for Windows x64.'
    & $dotnet publish 'src\XVPN.App\XVPN.App.csproj' -c Release -o $publish --nologo "-p:RestoreConfigFile=$root\NuGet.Config" @extra
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $exe -PathType Leaf)) {
        throw 'Build failed. Quit XVPN and check access to nuget.org, then retry.'
    }
    [IO.File]::WriteAllText((Join-Path $setup 'built-version'), $version)
}

if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { throw 'XVPN requires 64-bit Windows on an x64 PC.' }
Push-Location -LiteralPath $root
try {
    [IO.Directory]::CreateDirectory($setup) | Out-Null
    Initialize-XvpnEngine
    $version = ([xml](Get-Content -LiteralPath 'Directory.Build.props' -Raw)).Project.PropertyGroup.Version
    $built = Get-Content -LiteralPath (Join-Path $setup 'built-version') -ErrorAction SilentlyContinue
    if ($Rebuild -or $version -ne $built -or !(Test-Path -LiteralPath $exe -PathType Leaf)) { Publish-Xvpn }
    if ($NoLaunch) {
        Write-Host "Ready: $exe"
    } else {
        Initialize-XvpnWebView
        Start-Process -FilePath $exe -WorkingDirectory $publish
    }
} finally { Pop-Location }
