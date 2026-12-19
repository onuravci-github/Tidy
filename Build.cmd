@echo off
rem Tidy - double-click to build. The exe goes to the App\ folder. Output: build.log
rem If the app is running, the running Tidy.exe / Tidy.dll are renamed to .old first.
setlocal
cd /d "%~dp0"
set "OUT=%~dp0App"
set "TMPOUT=%~dp0obj\build-out"
echo Building Tidy... (details: build.log)
if exist "%TMPOUT%" rmdir /s /q "%TMPOUT%"
dotnet build Tidy.csproj -c Release -o "%TMPOUT%" -nologo > build.log 2>&1
if errorlevel 1 (
  echo.
  echo ERROR: build failed. See build.log for details.
  if not "%1"=="/q" pause
  exit /b 1
)
if not exist "%OUT%" mkdir "%OUT%"
del /q "%OUT%\*.old" 2>nul
for %%F in (Tidy.exe Tidy.dll) do (
  if exist "%OUT%\%%F" (
    del /q "%OUT%\%%F" 2>nul
    if exist "%OUT%\%%F" ren "%OUT%\%%F" "%%F.old"
  )
)
xcopy /y /e /q "%TMPOUT%\*" "%OUT%\" >> build.log
if errorlevel 1 (
  echo ERROR: could not copy the files to the App folder. See build.log for details.
  if not "%1"=="/q" pause
  exit /b 1
)
echo Done: %OUT%\Tidy.exe
if not "%1"=="/q" "%SystemRoot%\System32\timeout.exe" /t 3 >nul
exit /b 0
