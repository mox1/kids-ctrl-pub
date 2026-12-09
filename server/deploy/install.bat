@echo off
rem Installs the KidsCtrl server on Windows 11, from the folder this file is in, as a service that starts with Windows:
rem   program   C:\Program Files\KidsCtrl Server
rem   data      C:\ProgramData\KidsCtrl Server     (database, keys, certificate, logs\server.log: back this folder up)
rem   service   KidsCtrlServer, under its own low-privilege account (NT SERVICE\KidsCtrlServer)
rem   firewall  an inbound rule for the server's HTTPS port
rem Run it again from a newer package to update: the data stays. uninstall.bat removes it.
rem
rem   install.bat [port]        (default 8443; run as administrator)
setlocal EnableExtensions DisableDelayedExpansion

set "SVC=KidsCtrlServer"
set "SRC=%~dp0"
set "PF=%ProgramFiles%"
if defined ProgramW6432 set "PF=%ProgramW6432%"
set "DEST=%PF%\KidsCtrl Server"
set "DATA=%ProgramData%\KidsCtrl Server"
set "PORT=%~1"
if "%PORT%"=="" set "PORT=8443"

fltmc >nul 2>&1
if errorlevel 1 goto :NeedAdmin
echo %PORT%| findstr /r "^[0-9][0-9]*$" >nul
if errorlevel 1 goto :BadPort
if not exist "%SRC%kidsctrl-server.exe" goto :Incomplete
if not exist "%SRC%e_sqlite3.dll" goto :Incomplete

set "UPDATE=no"
sc query %SVC% >nul 2>&1
if errorlevel 1 goto :Copy
set "UPDATE=yes"
echo Stopping the installed server...
sc stop %SVC% >nul 2>&1
set /a TRIES=0
:WaitStopped
sc query %SVC% | find "STOPPED" >nul
if not errorlevel 1 goto :Copy
set /a TRIES+=1
if %TRIES% geq 30 goto :StillRunning
ping -n 2 127.0.0.1 >nul
goto :WaitStopped

:Copy
echo Copying the server to "%DEST%"...
if /i "%SRC%"=="%DEST%\" goto :Register
if not exist "%DEST%" mkdir "%DEST%"
copy /y "%SRC%kidsctrl-server.exe" "%DEST%\" >nul
if errorlevel 1 goto :CopyFailed
copy /y "%SRC%e_sqlite3.dll" "%DEST%\" >nul
if errorlevel 1 goto :CopyFailed
copy /y "%SRC%uninstall.bat" "%DEST%\" >nul
if not exist "%SRC%downloads" goto :Register
robocopy "%SRC%downloads" "%DEST%\downloads" /MIR /R:2 /W:1 /NJH /NJS /NFL /NDL /NP >nul
if errorlevel 8 goto :CopyFailed

:Register
set "BIN=\"%DEST%\kidsctrl-server.exe\" run --data \"%DATA%\" --port %PORT% --log \"%DATA%\logs\server.log\""
if "%UPDATE%"=="yes" goto :Reconfigure
sc create %SVC% binPath= "%BIN%" start= auto obj= "NT SERVICE\%SVC%" DisplayName= "KidsCtrl Server" >nul
if errorlevel 1 goto :ServiceFailed
goto :Configure
:Reconfigure
rem An update keeps the service's own arguments (its port, anything you added) unless a port is given here.
if not "%~1"=="" sc config %SVC% binPath= "%BIN%" >nul
sc config %SVC% start= auto >nul
if errorlevel 1 goto :ServiceFailed

:Configure
sc description %SVC% "The KidsCtrl family server: the parents' page, and the rules for the children's PCs." >nul
rem Windows starts it again if it ever ends without being stopped.
sc failure %SVC% reset= 86400 actions= restart/5000/restart/10000/restart/30000 >nul

rem The data folder: only the service's own account, SYSTEM (S-1-5-18) and the Administrators (S-1-5-32-544).
if not exist "%DATA%" mkdir "%DATA%"
icacls "%DATA%" /inheritance:r /grant:r "NT SERVICE\%SVC%:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" >nul
if errorlevel 1 goto :DataFailed

rem The port the service really uses (an update without a port keeps its own): from "BINARY_PATH_NAME : <arguments>".
for /f "tokens=1,2,*" %%A in ('sc qc %SVC% ^| find "--port"') do call :PortFrom %%C

netsh advfirewall firewall delete rule name="KidsCtrl Server" >nul 2>&1
netsh advfirewall firewall add rule name="KidsCtrl Server" dir=in action=allow protocol=TCP localport=%PORT% program="%DEST%\kidsctrl-server.exe" >nul
if errorlevel 1 echo Could not add the firewall rule: allow TCP port %PORT% in Windows Defender Firewall yourself.

echo Starting the server...
sc start %SVC% >nul
set /a TRIES=0
:WaitRunning
sc query %SVC% | find "RUNNING" >nul
if not errorlevel 1 goto :Started
set /a TRIES+=1
if %TRIES% geq 30 goto :StartFailed
ping -n 2 127.0.0.1 >nul
goto :WaitRunning

:Started
rem A server that can't use its port or its data folder ends a moment after it starts.
ping -n 4 127.0.0.1 >nul
sc query %SVC% | find "RUNNING" >nul
if errorlevel 1 goto :StartFailed
echo.
"%DEST%\kidsctrl-server.exe" --version
echo is running as the Windows service "%SVC%".
echo   Parent page : https://%COMPUTERNAME%:%PORT%/   (or this computer's IP address)
echo   Log         : "%DATA%\logs\server.log"
echo   Data        : "%DATA%"  (back it up)
if "%UPDATE%"=="yes" goto :Done
echo.
echo Open the parent page now: the first visitor to a new server becomes its administrator.
goto :Done

:PortFrom
rem Called with the service's arguments: finds the number after --port.
if "%~1"=="" goto :eof
if "%~1"=="--port" set "PORT=%~2"
shift
goto :PortFrom

:NeedAdmin
echo This needs an administrator: right-click install.bat and choose "Run as administrator".
goto :Failed
:BadPort
echo The port must be a number, for example: install.bat 8443
goto :Failed
:Incomplete
echo kidsctrl-server.exe or e_sqlite3.dll is missing from "%SRC%". Unpack the whole package first.
goto :Failed
:StillRunning
echo The installed server didn't stop. Stop the service "%SVC%" in Services, then run this again.
goto :Failed
:CopyFailed
echo Copying to "%DEST%" failed. Nothing was changed in the data folder.
if "%UPDATE%"=="yes" sc start %SVC% >nul 2>&1
goto :Failed
:ServiceFailed
echo The Windows service "%SVC%" could not be set up. Run this to see why:  sc qc %SVC%
goto :Failed
:DataFailed
echo The data folder "%DATA%" could not be made private to the service.
goto :Failed
:StartFailed
echo The server didn't stay running. Its log says why: "%DATA%\logs\server.log"
if exist "%DATA%\logs\server.log" powershell -NoProfile -Command "Get-Content -LiteralPath (Join-Path $env:ProgramData 'KidsCtrl Server\logs\server.log') -Tail 15"
goto :Failed

:Failed
echo.
pause
exit /b 1

:Done
echo.
pause
exit /b 0
