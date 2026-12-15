@echo off
rem Builds LiquidBarTAP.dll (x64). Run from any shell; finds MSVC via vswhere
rem unless already inside a Developer Command Prompt.
setlocal
cd /d "%~dp0"

where cl >nul 2>nul
if not errorlevel 1 goto build
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%i"
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1

:build
if not exist out mkdir out
cl /nologo /std:c++20 /EHsc /O2 /MT /W3 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX ^
   /Foout\ tap.cpp /LD /Feout\LiquidBarTAP.dll ^
   /link /DEF:tap.def windowsapp.lib ole32.lib oleaut32.lib user32.lib || exit /b 1
echo Built %~dp0out\LiquidBarTAP.dll
