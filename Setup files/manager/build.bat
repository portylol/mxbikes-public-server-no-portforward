@echo off
rem Builds MxbManager.exe, "MXB Manager.exe" (launcher) and setup\Setup.exe with the C# compiler that ships with Windows (.NET Framework 4.8) - nothing to install.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (echo .NET Framework 4.8 compiler not found at %CSC% & exit /b 1)
if not exist app.ico if exist setup\make-icon.ps1 powershell -NoProfile -ExecutionPolicy Bypass -File setup\make-icon.ps1 >nul
set ICON=
if exist app.ico set ICON=/win32icon:app.ico
rem WebView2 (the app window): Microsoft's official package from NuGet, kept in lib\ and copied next to the exe
for %%F in (Microsoft.Web.WebView2.Core.dll Microsoft.Web.WebView2.WinForms.dll WebView2Loader.dll) do (
 if not exist "lib\%%F" (echo Missing lib\%%F - see README "Building" & exit /b 1)
 copy /y "lib\%%F" . >nul
)
"%CSC%" /nologo /optimize+ /platform:x64 /target:winexe /nowarn:4014 /out:MxbManager.exe %ICON% ^
 /r:System.Web.Extensions.dll /r:System.Management.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Xml.dll ^
 /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:lib\Microsoft.Web.WebView2.Core.dll /r:lib\Microsoft.Web.WebView2.WinForms.dll ^
 src\*.cs
if errorlevel 1 (echo BUILD FAILED: MxbManager.exe & exit /b 1)
"%CSC%" /nologo /optimize+ /platform:anycpu /target:winexe /out:"MXB Manager.exe" %ICON% /r:System.Windows.Forms.dll setup\Launcher.cs
if errorlevel 1 (echo BUILD FAILED: MXB Manager.exe & exit /b 1)
if exist setup\Setup.cs (
 "%CSC%" /nologo /optimize+ /platform:anycpu /target:winexe /out:setup\Setup.exe %ICON% /win32manifest:setup\Setup.manifest ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll setup\Setup.cs
 if errorlevel 1 (echo BUILD FAILED: Setup.exe & exit /b 1)
)
echo Built MxbManager.exe, MXB Manager.exe and setup\Setup.exe
