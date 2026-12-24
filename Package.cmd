@echo off
rem Tidy - builds the installer with the Creaps Installer: Dist\Tidy-0.0.13-Setup.exe (+ .sha256)
rem Release build without test code (-p:NoTests=true). Output: package.log
rem creaps-pack.exe: CREAPS_PACK, or ..\CreapsInstaller\Dist\creaps-pack.exe when the repos sit side by side.
setlocal
cd /d "%~dp0"
echo Packaging Tidy... (details: package.log)
if exist "Dist\publish" rmdir /s /q "Dist\publish"
dotnet publish Tidy.csproj -c Release -r win-x64 --self-contained false -p:NoTests=true -p:DebugType=none -p:DebugSymbols=false -o Dist\publish -nologo > package.log 2>&1 || goto failed
set "PACK=%CREAPS_PACK%"
if "%PACK%"=="" set "PACK=%~dp0..\CreapsInstaller\Dist\creaps-pack.exe"
if not exist "%PACK%" (echo creaps-pack.exe not found. Run CreapsInstaller\Package.cmd first, or set CREAPS_PACK. & goto failed)
"%PACK%" Installer\manifest.json --out Dist >> package.log 2>&1 || goto failed
echo Done: Dist\Tidy-0.0.13-Setup.exe
goto end
:failed
echo.
echo FAILED - see package.log
if not "%~1"=="/q" pause
exit /b 1
:end
if not "%~1"=="/q" "%SystemRoot%\System32\timeout.exe" /t 3 >nul
exit /b 0
