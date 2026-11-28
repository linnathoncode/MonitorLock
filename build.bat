@echo off
rem Builds MonitorLock.exe with the C# compiler that ships with Windows (.NET Framework 4.x). No SDK needed.
rem /subsystemversion:6.00 gives the window modern frame metrics (csc defaults to 4.0, which draws a thinner,
rem pre-Vista frame and crowds the title-bar icon against the edge).
rem The Inter fonts and paper grain in assets\ are embedded in the exe, so it stays a single file.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /subsystemversion:6.00 /optimize+ /out:MonitorLock.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  /resource:assets\inter-latin-400-normal.ttf,Inter400.ttf ^
  /resource:assets\inter-latin-500-normal.ttf,Inter500.ttf ^
  /resource:assets\inter-latin-600-normal.ttf,Inter600.ttf ^
  /resource:assets\surface-grain.png,surface-grain.png ^
  MonitorLock.cs
if %errorlevel% neq 0 exit /b %errorlevel%
echo Built MonitorLock.exe
