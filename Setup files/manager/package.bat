@echo off
rem Builds the release zip:
rem   MXB-Server-Manager-<ver>.zip
rem     Install.bat               <- people double-click this
rem     Setup files\Setup.exe     <- the setup wizard
rem     Setup files\manager\...   <- what gets installed
rem Personal data (config.json, players.json, stats.json, logs, backups) is never included.
cd /d "%~dp0"
call "%~dp0build.bat" || exit /b 1
set VER=1.1.0
set OUT=dist
set ROOT=%OUT%\MXB-Server-Manager-%VER%
set FILES=%ROOT%\Setup files
set M=%FILES%\manager
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%M%\www" "%M%\src" "%M%\setup" "%M%\lib"
copy /y setup\Setup.exe "%FILES%\" >nul
copy /y setup\Install.bat "%ROOT%\" >nul
copy /y README.md "%ROOT%\README.txt" >nul
copy /y MxbManager.exe "%M%\" >nul
copy /y "MXB Manager.exe" "%M%\" >nul
rem the app window (WebView2) - needed next to MxbManager.exe; lib\ keeps a copy for rebuilding
copy /y lib\*.dll "%M%\" >nul
copy /y lib\*.* "%M%\lib\" >nul
copy /y README.md "%M%\" >nul
copy /y build.bat "%M%\" >nul
copy /y package.bat "%M%\" >nul
if exist app.ico copy /y app.ico "%M%\" >nul
if exist LICENSE copy /y LICENSE "%M%\" >nul
copy /y www\*.* "%M%\www\" >nul
copy /y src\*.cs "%M%\src\" >nul
copy /y setup\*.cs "%M%\setup\" >nul
copy /y setup\Setup.manifest "%M%\setup\" >nul
copy /y setup\make-icon.ps1 "%M%\setup\" >nul
copy /y setup\Install.bat "%M%\setup\" >nul
copy /y setup\make-zip.ps1 "%M%\setup\" >nul
powershell -NoProfile -ExecutionPolicy Bypass -File setup\make-zip.ps1 -Source "%ROOT%" -Zip "%CD%\%OUT%\MXB-Server-Manager-%VER%.zip" >nul
if errorlevel 1 (echo PACKAGE FAILED & exit /b 1)
echo Created %OUT%\MXB-Server-Manager-%VER%.zip
