@echo off
rem Builds dist\CoreGlow.exe with the C# compiler that ships with Windows (.NET Framework 4.8).
rem Nothing to install. Output: dist\CoreGlow.exe, dist\CoreGlow.exe.config, dist\lib\*.dll
rem Usage: build.bat [output folder]   (default: dist)
setlocal
cd /d "%~dp0"
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "WPF=%FW%\WPF"
set "OUT=%~1"
if "%OUT%"=="" set "OUT=dist"

if not exist "%FW%\csc.exe" (
  echo Khong tim thay %FW%\csc.exe ^(.NET Framework 4.8^).
  exit /b 1
)
if not exist "%OUT%\lib" mkdir "%OUT%\lib"

"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 ^
  /out:"%OUT%\CoreGlow.exe" /win32manifest:src\app.manifest ^
  /r:"%WPF%\PresentationCore.dll" /r:"%WPF%\PresentationFramework.dll" /r:"%WPF%\WindowsBase.dll" ^
  /r:"%FW%\System.Xaml.dll" /r:"%FW%\System.Web.Extensions.dll" ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:lib\LibreHardwareMonitorLib.dll ^
  src\*.cs
if errorlevel 1 (
  echo.
  echo BUILD FAILED
  exit /b 1
)

copy /y src\app.config "%OUT%\CoreGlow.exe.config" >nul
copy /y lib\*.dll "%OUT%\lib\" >nul
copy /y NOTICE.txt "%OUT%\" >nul
rem PawnIO driver installer (official, unmodified) - the app offers to run it when the driver is missing
if not exist "%OUT%\redist" mkdir "%OUT%\redist"
copy /y redist\PawnIO_setup.exe "%OUT%\redist\" >nul
echo Build OK: %OUT%\CoreGlow.exe
