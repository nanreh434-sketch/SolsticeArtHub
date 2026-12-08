$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot

$env:PAYMENT_PROVIDER = 'xendit'
$env:XENDIT_MODE = 'test'

$secureValue = Read-Host 'Paste your NEW Xendit TEST secret key' -AsSecureString
$credential = [System.Management.Automation.PSCredential]::new('xendit', $secureValue)
$secretKey = $credential.GetNetworkCredential().Password
if ([string]::IsNullOrWhiteSpace($secretKey) -or -not $secretKey.StartsWith('xnd_development_', [System.StringComparison]::Ordinal)) {
    throw 'The key was not accepted. Use a new Xendit development/test secret key.'
}

$secureValue = Read-Host 'Paste the Xendit webhook callback token' -AsSecureString
$credential = [System.Management.Automation.PSCredential]::new('xendit', $secureValue)
$webhookToken = $credential.GetNetworkCredential().Password
if ([string]::IsNullOrWhiteSpace($webhookToken)) {
    throw 'A webhook callback token is required.'
}

$detectedTunnelUrl = $null
try {
    $ready = Invoke-RestMethod 'http://127.0.0.1:20241/ready' -TimeoutSec 2 -ErrorAction Stop
    if ($ready.readyConnections -gt 0) {
        $qt = Invoke-RestMethod 'http://127.0.0.1:20241/quicktunnel' -TimeoutSec 2 -ErrorAction Stop
        if ($qt.hostname) {
            $detectedTunnelUrl = 'https://' + $qt.hostname
        }
    }
} catch {
}

if ($detectedTunnelUrl) {
    $publicUrl = Read-Host "Enter your public HTTPS URL (press Enter to use detected $detectedTunnelUrl)"
    if ([string]::IsNullOrWhiteSpace($publicUrl)) {
        $publicUrl = $detectedTunnelUrl
    }
} else {
    $publicUrl = Read-Host 'Enter your public HTTPS URL (not localhost)'
}
if (-not [System.Uri]::IsWellFormedUriString($publicUrl, [System.UriKind]::Absolute)) {
    throw 'Enter a valid public HTTPS URL.'
}
$publicUri = [System.Uri]$publicUrl
if ($publicUri.Scheme -ne 'https' -or @('localhost', '127.0.0.1', '::1') -contains $publicUri.Host) {
    throw 'Xendit requires a public HTTPS URL; localhost is not accepted.'
}

Get-Process -Name 'SolsticeArtHub' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

$listener = Get-NetTCPConnection -LocalPort 5080 -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
if ($listener) {
    $process = Get-CimInstance Win32_Process -Filter "ProcessId = $($listener.OwningProcess)"
    if (-not $process -or $process.CommandLine -notlike '*SolsticeArtHub*') {
        throw 'Port 5080 is being used by another app. Stop that app, then run this script again.'
    }

    Stop-Process -Id $listener.OwningProcess
    Start-Sleep -Seconds 1
}

$env:XENDIT_SECRET_KEY = $secretKey
$env:XENDIT_WEBHOOK_TOKEN = $webhookToken
$env:XENDIT_PUBLIC_BASE_URL = $publicUri.AbsoluteUri.TrimEnd('/')
$env:ASPNETCORE_URLS = 'http://localhost:5080'

$dotnetPath = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnetPath)) {
    throw ".NET was not found at $dotnetPath."
}

Write-Host 'Starting Solstice Art Hub in Xendit test mode. Keep this terminal open; press Ctrl+C to stop.'
& $dotnetPath run --no-launch-profile --project (Join-Path $PSScriptRoot 'SolsticeArtHub.csproj')
