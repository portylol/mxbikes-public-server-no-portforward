@echo off
rem Builds the release ("package.bat nobuild" packages exes that are already built, e.g. after code signing):
rem   dist\MXB-Server-Manager-<ver>.zip
rem     Setup.exe                     <- people double-click this (after extracting the zip)
rem     README.txt, LICENSE.txt, THIRD_PARTY_NOTICES.txt
rem     Setup files\manager\...       <- what gets installed: the program, its web panel and Microsoft's WebView2 files
rem   dist\SHA256SUMS.txt             <- checksums; Update now refuses a download that doesn't match
rem Only programs and their documents go in the zip: the source code is on GitHub, not in the download.
rem Personal data (config.json, players.json, members.json, stats.json, logs, backups) is never included.
cd /d "%~dp0"
if /i not "%~1"=="nobuild" call "%~dp0build.bat" || exit /b 1
set VER=1.2.8
set OUT=dist
set ROOT=%OUT%\MXB-Server-Manager-%VER%
set M=%ROOT%\Setup files\manager
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%M%\www"
copy /y setup\Setup.exe "%ROOT%\" >nul
copy /y README.md "%ROOT%\README.txt" >nul
copy /y LICENSE "%ROOT%\LICENSE.txt" >nul
copy /y THIRD_PARTY_NOTICES.txt "%ROOT%\" >nul
copy /y MxbManager.exe "%M%\" >nul
copy /y lib\Microsoft.Web.WebView2.Core.dll "%M%\" >nul
copy /y lib\Microsoft.Web.WebView2.WinForms.dll "%M%\" >nul
copy /y lib\WebView2Loader.dll "%M%\" >nul
copy /y lib\WebView2-LICENSE.txt "%M%\" >nul
copy /y README.md "%M%\" >nul
copy /y LICENSE "%M%\LICENSE.txt" >nul
copy /y THIRD_PARTY_NOTICES.txt "%M%\" >nul
if exist app.ico copy /y app.ico "%M%\" >nul
copy /y www\*.* "%M%\www\" >nul
powershell -NoProfile -ExecutionPolicy Bypass -File setup\make-zip.ps1 -Source "%ROOT%" -Zip "%CD%\%OUT%\MXB-Server-Manager-%VER%.zip" >nul
if errorlevel 1 (echo PACKAGE FAILED & exit /b 1)
powershell -NoProfile -Command "$h=(Get-FileHash -Algorithm SHA256 '%OUT%\MXB-Server-Manager-%VER%.zip').Hash.ToLower(); [IO.File]::WriteAllText('%CD%\%OUT%\SHA256SUMS.txt', $h + '  MXB-Server-Manager-%VER%.zip' + [char]10)"
if errorlevel 1 (echo PACKAGE FAILED: checksums & exit /b 1)
echo Created %OUT%\MXB-Server-Manager-%VER%.zip and %OUT%\SHA256SUMS.txt
