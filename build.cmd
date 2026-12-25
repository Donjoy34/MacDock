@echo off
rem Makes "MacDock Setup.exe": one file that is both the installer and the program.
cd /d "%~dp0"
set F=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set C="%F%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /lib:"%F%\WPF" /r:PresentationCore.dll /r:PresentationFramework.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:UIAutomationTypes.dll /r:System.Runtime.dll /r:System.Runtime.WindowsRuntime.dll /r:"%WINDIR%\System32\WinMetadata\Windows.Networking.winmd" /r:"%WINDIR%\System32\WinMetadata\Windows.Foundation.winmd"
%C% /out:shader.exe MacDock.cs Setup.cs || exit /b 1
start "" /wait shader.exe --shader glass.ps
if errorlevel 1 (echo GLASS SHADER FAILED & exit /b 1)
%C% /out:"MacDock Setup.exe" /resource:glass.ps /win32icon:MacDock.ico MacDock.cs Setup.cs || exit /b 1
del shader.exe glass.ps
start "" /wait "MacDock Setup.exe" --test
if errorlevel 1 (echo SELF-TEST FAILED & exit /b 1)
echo Built OK, self-test passed