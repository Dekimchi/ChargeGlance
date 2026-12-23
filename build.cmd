@echo off
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
set "WPF=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF"
if not exist "%WPF%" set "WPF=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\WPF"
set COMMON=/nologo /optimize+ /lib:"%WPF%" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:UIAutomationProvider.dll /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /resource:"%~dp0Theme.xaml",Theme.xaml /resource:"%~dp0app.png",app.png /win32manifest:"%~dp0app.manifest"
if /i "%~1"=="test" goto test
if /i "%~1"=="icons" powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0make-icon.ps1"
if errorlevel 1 exit /b 1
"%CSC%" %COMMON% /target:winexe /win32icon:"%~dp0app.ico" /out:"%~dp0ChargeGlance.exe" "%~dp0*.cs"
if errorlevel 1 exit /b 1
"%CSC%" %COMMON% /target:exe /win32icon:"%~dp0app.ico" /out:"%~dp0ChargeGlanceCli.exe" "%~dp0*.cs"
if errorlevel 1 exit /b 1
echo Built %~dp0ChargeGlance.exe
echo Built %~dp0ChargeGlanceCli.exe
if /i not "%~1"=="setup" exit /b 0
if not exist "%~dp0dist" mkdir "%~dp0dist"
"%CSC%" %COMMON% /target:winexe /main:Setup /win32icon:"%~dp0app.ico" /resource:"%~dp0ChargeGlance.exe",payload.ChargeGlance.exe /resource:"%~dp0ChargeGlanceCli.exe",payload.ChargeGlanceCli.exe /out:"%~dp0dist\ChargeGlance-Setup.exe" "%~dp0*.cs" "%~dp0installer\*.cs"
if errorlevel 1 exit /b 1
echo Built %~dp0dist\ChargeGlance-Setup.exe
exit /b 0
:test
set "TESTEXE=%TEMP%\AMBatteryTests-%RANDOM%-%RANDOM%.exe"
"%CSC%" %COMMON% /target:exe /main:BatteryTests /out:"%TESTEXE%" "%~dp0*.cs" "%~dp0installer\*.cs" "%~dp0tests\BatteryTests.cs"
if errorlevel 1 exit /b 1
"%TESTEXE%" %2
set "RESULT=%ERRORLEVEL%"
del "%TESTEXE%"
exit /b %RESULT%
