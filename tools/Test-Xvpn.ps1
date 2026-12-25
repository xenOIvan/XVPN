# Run while connected. No profile reads, proxy changes or direct-IP baseline.
[CmdletBinding()]
param(
    [ValidateRange(1,65535)][int]$Port = 10808,
    [switch]$ProxyOnly
)
$ErrorActionPreference = 'Stop'

function Get-XvpnListenerOwner {
    $apps = @(Get-Process -Name XVPN -ErrorAction SilentlyContinue)
    $engines = @(Get-CimInstance Win32_Process -Filter "Name='xray.exe'" |
        Where-Object ParentProcessId -In $apps.Id)
    $listener = Get-NetTCPConnection -LocalPort $Port -LocalAddress 127.0.0.1 -State Listen -ErrorAction SilentlyContinue
    if (!$listener -or $listener.OwningProcess -notin $engines.ProcessId) {
        throw "No XVPN-owned Xray listener on 127.0.0.1:$Port. Check the connection and port."
    }
    return $listener.OwningProcess
}

if (Get-Process -Name v2rayN -ErrorAction SilentlyContinue) {
    throw 'v2rayN is running. Exit it first to isolate XVPN.'
}
$owner = Get-XvpnListenerOwner
"PASS  XVPN owns the local Xray listener on port $Port. v2rayN is closed."
$paths = [ordered]@{
    SOCKS = @('--proxy', "socks5h://127.0.0.1:$Port", '--noproxy', 'localhost')
    HTTP  = @('--proxy', "http://127.0.0.1:$Port", '--noproxy', 'localhost')
}
if (!$ProxyOnly) {
    $address = (Resolve-DnsName www.cloudflare.com -Type A | Where-Object Type -EQ A |
        Select-Object -First 1).IPAddress
    $route = Find-NetRoute -RemoteIPAddress $address | Select-Object -Last 1
    if ($route.InterfaceAlias -ne 'xray_tun') {
        throw 'Windows did not select xray_tun. Check TUN mode or run with -ProxyOnly.'
    }
    $paths['TUN'] = @('--noproxy', '*', '--resolve', "www.cloudflare.com:443:$address")
    'PASS  Windows selected xray_tun for the test destination.'
}

$exits = foreach ($name in $paths.Keys) {
    $options = $paths[$name]
    $lines = & curl.exe -q -4 @options --silent --fail --connect-timeout 6 --max-time 15 --max-filesize 16384 --write-out '\nstatus=%{http_code} tls=%{ssl_verify_result}' 'https://www.cloudflare.com/cdn-cgi/trace'
    if ($LASTEXITCODE -ne 0 -or $lines -notcontains 'status=200 tls=0') {
        throw "$name failed the Cloudflare HTTPS check (curl exit $LASTEXITCODE). See Traffic in XVPN."
    }
    $exitLine = $lines | Where-Object { $_ -match '^ip=[0-9a-fA-F.:]+$' }
    if (@($exitLine).Count -ne 1) { throw "$name returned an unexpected trace response." }
    $location = $lines | Where-Object { $_ -match '^loc=[A-Z]{2}$' }
    Write-Host "PASS  $name HTTPS 200 $location"
    $exitLine
}
if ((Get-XvpnListenerOwner) -ne $owner) { throw 'Xray restarted during the check. Run it again.' }
if (@($exits | Sort-Object -Unique).Count -ne 1) {
    throw 'The tested paths used different exits. Check routing rules or a rotating provider.'
}
'PASS  All tested paths used the same exit. DNS, IPv6 and other destinations are outside this check.'
