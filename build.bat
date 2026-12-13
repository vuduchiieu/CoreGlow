@echo off
rem Builds CoreGlowSetup.exe: one installer file with the app, its DLLs and the PawnIO
rem driver installer inside. Uses the C# compiler that ships with Windows (.NET Framework 4.8),
rem nothing to install.
rem
rem   build.bat               -> dist\CoreGlowSetup.exe   (dist\ is git-ignored)
rem   (the icon is assets\CoreGlow.ico; redraw it with tools\make_icon.bat)
rem   build.bat app [folder]  -> only the app (CoreGlow.exe + lib + redist) into [folder]
rem                              (default obj\app), for testing without installing
setlocal
cd /d "%~dp0"
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "WPF=%FW%\WPF"
set "REFS=/r:"%WPF%\PresentationCore.dll" /r:"%WPF%\PresentationFramework.dll" /r:"%WPF%\WindowsBase.dll" /r:"%FW%\System.Xaml.dll""

if not exist "%FW%\csc.exe" (
  echo Khong tim thay %FW%\csc.exe ^(.NET Framework 4.8^).
  exit /b 1
)

set "APPOUT=obj\app"
if /i "%~1"=="app" if not "%~2"=="" set "APPOUT=%~2"
if /i "%APPOUT%"=="obj\app" if exist obj\app rmdir /s /q obj\app

rem ---- 1. the app --------------------------------------------------------------------
if not exist "%APPOUT%\lib" mkdir "%APPOUT%\lib"
if not exist "%APPOUT%\redist" mkdir "%APPOUT%\redist"
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 ^
  /out:"%APPOUT%\CoreGlow.exe" /win32manifest:src\app.manifest /win32icon:assets\CoreGlow.ico %REFS% ^
  /r:"%FW%\System.Web.Extensions.dll" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll ^
  /r:lib\LibreHardwareMonitorLib.dll src\*.cs
if errorlevel 1 goto :failed
copy /y src\app.config "%APPOUT%\CoreGlow.exe.config" >nul
copy /y lib\*.dll "%APPOUT%\lib\" >nul
copy /y redist\PawnIO_setup.exe "%APPOUT%\redist\" >nul
copy /y NOTICE.txt "%APPOUT%\" >nul

if /i "%~1"=="app" (
  echo Build OK: %APPOUT%\CoreGlow.exe
  exit /b 0
)

rem ---- 2. pack the app ----------------------------------------------------------------
if exist obj\payload.zip del obj\payload.zip
powershell -NoProfile -NonInteractive -Command ^
  "Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::CreateFromDirectory('%CD%\obj\app', '%CD%\obj\payload.zip', [IO.Compression.CompressionLevel]::Optimal, $false)"
if errorlevel 1 goto :failed

rem ---- 3. the installer with the app inside -------------------------------------------
if not exist dist mkdir dist
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 ^
  /out:dist\CoreGlowSetup.exe /win32manifest:setup\setup.manifest /win32icon:assets\CoreGlow.ico %REFS% ^
  /r:"%FW%\System.IO.Compression.dll" /resource:obj\payload.zip,payload.zip /resource:assets\CoreGlow.ico,icon.ico setup\*.cs
if errorlevel 1 goto :failed

echo Build OK: dist\CoreGlowSetup.exe
exit /b 0

:failed
echo.
echo BUILD FAILED
exit /b 1
