@echo off
rem Removes the KidsCtrl server that install.bat set up: the Windows service, the firewall rule and the program folder.
rem The data folder (C:\ProgramData\KidsCtrl Server) stays, so installing again finds the same family, PCs and keys.
rem
rem   uninstall.bat        (run as administrator)
setlocal EnableExtensions DisableDelayedExpansion

set "SVC=KidsCtrlServer"
set "PF=%ProgramFiles%"
if defined ProgramW6432 set "PF=%ProgramW6432%"
set "DEST=%PF%\KidsCtrl Server"
set "DATA=%ProgramData%\KidsCtrl Server"

fltmc >nul 2>&1
if errorlevel 1 goto :NeedAdmin

sc query %SVC% >nul 2>&1
if errorlevel 1 goto :Files
echo Stopping the server...
sc stop %SVC% >nul 2>&1
set /a TRIES=0
:WaitStopped
sc query %SVC% | find "STOPPED" >nul
if not errorlevel 1 goto :Delete
set /a TRIES+=1
if %TRIES% geq 30 goto :Delete
ping -n 2 127.0.0.1 >nul
goto :WaitStopped
:Delete
sc delete %SVC% >nul

:Files
netsh advfirewall firewall delete rule name="KidsCtrl Server" >nul 2>&1
echo The KidsCtrl server was removed.
echo Its data is still in "%DATA%": delete that folder yourself if you want it gone.
echo.
pause
rem Last, on one line: this file may be inside the folder being deleted.
cd /d "%SystemRoot%"
(goto) 2>nul & if exist "%DEST%" rd /s /q "%DEST%"

:NeedAdmin
echo This needs an administrator: right-click uninstall.bat and choose "Run as administrator".
echo.
pause
exit /b 1
