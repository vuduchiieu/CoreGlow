@echo off
rem Redraws assets\CoreGlow.ico from tools\MakeIcon.cs (no extra tools needed).
rem   tools\make_icon.bat [preview folder]   - optional: also save each size as PNG there
setlocal
cd /d "%~dp0.."
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "WPF=%FW%\WPF"
if not exist obj mkdir obj
"%FW%\csc.exe" /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /out:obj\MakeIcon.exe ^
  /r:"%WPF%\PresentationCore.dll" /r:"%WPF%\PresentationFramework.dll" /r:"%WPF%\WindowsBase.dll" ^
  /r:"%FW%\System.Xaml.dll" tools\MakeIcon.cs
if errorlevel 1 exit /b 1
obj\MakeIcon.exe assets\CoreGlow.ico %1
