@echo off
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
set "WPF=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF"
if not exist "%WPF%" set "WPF=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\WPF"
set COMMON=/nologo /optimize+ /lib:"%WPF%" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:UIAutomationProvider.dll /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /resource:"%~dp0src\UI\Theme.xaml",Theme.xaml /resource:"%~dp0assets\app.png",app.png /win32manifest:"%~dp0assets\app.manifest"
if /i "%~1"=="test" goto test
if /i "%~1"=="icons" powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\make-icon.ps1"
if errorlevel 1 exit /b 1
if not exist "%~dp0bin" mkdir "%~dp0bin"
"%CSC%" %COMMON% /target:winexe /win32icon:"%~dp0assets\app.ico" /out:"%~dp0bin\ChargeGlance.exe" /recurse:"%~dp0src\*.cs"
if errorlevel 1 exit /b 1
"%CSC%" %COMMON% /target:exe /win32icon:"%~dp0assets\app.ico" /out:"%~dp0bin\ChargeGlanceCli.exe" /recurse:"%~dp0src\*.cs"
if errorlevel 1 exit /b 1
echo Built %~dp0bin\ChargeGlance.exe
echo Built %~dp0bin\ChargeGlanceCli.exe
if /i not "%~1"=="setup" exit /b 0
if not exist "%~dp0dist" mkdir "%~dp0dist"
"%CSC%" %COMMON% /target:winexe /main:Setup /win32icon:"%~dp0assets\app.ico" /resource:"%~dp0bin\ChargeGlance.exe",payload.ChargeGlance.exe /resource:"%~dp0bin\ChargeGlanceCli.exe",payload.ChargeGlanceCli.exe /out:"%~dp0dist\ChargeGlance-Setup.exe" /recurse:"%~dp0src\*.cs" "%~dp0installer\*.cs"
if errorlevel 1 exit /b 1
echo Built %~dp0dist\ChargeGlance-Setup.exe
exit /b 0
:test
set "TESTEXE=%TEMP%\AMBatteryTests-%RANDOM%-%RANDOM%.exe"
"%CSC%" %COMMON% /target:exe /main:BatteryTests /out:"%TESTEXE%" /recurse:"%~dp0src\*.cs" "%~dp0installer\*.cs" "%~dp0tests\BatteryTests.cs"
if errorlevel 1 exit /b 1
"%TESTEXE%" %2
set "RESULT=%ERRORLEVEL%"
del "%TESTEXE%"
exit /b %RESULT%
