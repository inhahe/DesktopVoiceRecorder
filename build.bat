@echo off
rem Builds Voice Recorder: runs the tests, then publishes VoiceRecorder.exe into this folder.
rem   build.bat                 framework-dependent single file (needs the .NET 10 Desktop Runtime)
rem   build.bat self-contained  bundles the runtime (bigger, needs nothing installed)
setlocal
cd /d "%~dp0"

set "SELFCONTAINED=false"
if /i "%~1"=="self-contained" set "SELFCONTAINED=true"

echo Running tests...
dotnet test tests\VoiceRecorder.Tests\VoiceRecorder.Tests.csproj -c Release --nologo -v quiet
if errorlevel 1 (
    echo.
    echo TESTS FAILED - nothing was published.
    exit /b 1
)

echo.
echo Publishing (self-contained=%SELFCONTAINED%)...
dotnet publish src\VoiceRecorder\VoiceRecorder.csproj -c Release -r win-x64 --self-contained %SELFCONTAINED% -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish --nologo -v quiet
if errorlevel 1 (
    echo.
    echo PUBLISH FAILED.
    exit /b 1
)

copy /y publish\VoiceRecorder.exe VoiceRecorder.exe >nul
echo.
echo Built %~dp0VoiceRecorder.exe
endlocal
