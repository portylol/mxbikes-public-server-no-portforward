@echo off
title MXB Server Manager - Install
set "SETUP=%~dp0Setup files\Setup.exe"
if not exist "%SETUP%" (
  echo.
  echo   The setup files weren't found.
  echo.
  echo   You probably opened this straight from inside the zip file.
  echo   Close this window, right-click the zip file, choose "Extract All...",
  echo   then open the extracted folder and double-click Install.bat again.
  echo.
  pause
  exit /b 1
)
echo.
echo   Starting the MXB Server Manager setup...
echo.
echo   If Windows says "Windows protected your PC", click "More info" and then "Run anyway".
echo   (This happens with free programs that aren't code-signed.)
echo.
start "" "%SETUP%"
timeout /t 8 >nul
