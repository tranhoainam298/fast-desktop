@echo off
if "%~1"=="" (
  echo Usage: %~nx0 "C:\path\to\fresh-build\fast-desktop.exe"
  exit /b 2
)
if not exist "%~1" (
  echo Candidate executable not found.
  exit /b 2
)
echo Run only in an authorized interactive session. Stop with Ctrl+C.
"%~1" daemon
exit /b %ERRORLEVEL%
