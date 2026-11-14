@echo off
rem Builds OpenHS-Recorder.exe (the payload folder is embedded in it) into bin\.
setlocal
cd /d "%~dp0"
dotnet build "src\OpenHSRecorder\OpenHSRecorder.csproj" -c Release -nologo -v q
if errorlevel 1 (
  echo build failed
  pause
  exit /b 1
)
if not exist bin mkdir bin
copy /y "src\OpenHSRecorder\bin\Release\net48\OpenHS-Recorder.exe" "bin\OpenHS-Recorder.exe" >nul
echo built bin\OpenHS-Recorder.exe
