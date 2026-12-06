@echo off
setlocal
cd /d "%~dp0"
set "fx=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
"%fx%\csc.exe" /nologo /codepage:65001 /platform:x64 /target:winexe /optimize+ /unsafe /out:VRAMAtelier.exe /resource:Window.xaml,Window.xaml /r:"%fx%\WPF\PresentationFramework.dll" /r:"%fx%\WPF\PresentationCore.dll" /r:"%fx%\WPF\WindowsBase.dll" /r:System.Windows.Forms.dll /r:System.Xaml.dll Atelier.cs Terminal.cs MemoryTest.cs
exit /b %errorlevel%
