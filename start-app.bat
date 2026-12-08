@echo off
setlocal
cd /d "%~dp0"

if not exist "%ProgramFiles%\dotnet\dotnet.exe" (
    echo .NET 10 SDK was not found at "%ProgramFiles%\dotnet\dotnet.exe".
    echo Install the .NET 10 SDK, then run this file again.
    pause
    exit /b 1
)

if "%PAYMENT_PROVIDER%"=="" set "PAYMENT_PROVIDER=demo"

powershell.exe -NoProfile -Command "Get-Process -Name 'SolsticeArtHub' -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep -Milliseconds 500"
start "Solstice Art Hub Server" "%ProgramFiles%\dotnet\dotnet.exe" run --no-launch-profile --project "%~dp0SolsticeArtHub.csproj"
powershell.exe -NoProfile -Command "for ($i = 0; $i -lt 20; $i++) { try { $null = Invoke-RestMethod 'http://127.0.0.1:5080/api/health' -TimeoutSec 2; exit 0 } catch { Start-Sleep -Seconds 1 } }"
start "" "http://127.0.0.1:5080/index.html"
