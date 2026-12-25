@echo off
setlocal
set "PORT=%~1"
if "%PORT%"=="" set "PORT=8080"

net session >nul 2>&1
if errorlevel 1 (
    echo Administrator rights are required.
    echo Right-click allow-firewall.cmd and choose "Run as administrator".
    pause
    exit /b 1
)

echo Allowing inbound TCP %PORT% on Private networks...
netsh advfirewall firewall delete rule name="FileShareServer TCP %PORT%" >nul 2>&1
netsh advfirewall firewall add rule name="FileShareServer TCP %PORT%" dir=in action=allow protocol=TCP localport=%PORT% profile=private >nul
if errorlevel 1 (
    echo Failed to add the firewall rule. Check the port number, for example: allow-firewall.cmd 8080
    pause
    exit /b 1
)

echo Done. The server on TCP port %PORT% is now reachable from other computers on your local network.
echo If Windows marks your network as Public, switch it to Private.
pause
