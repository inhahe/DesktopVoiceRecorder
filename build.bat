@echo off
rem Builds Voice Recorder: runs the tests, then publishes VoiceRecorder.exe into this folder.
rem   build.bat                 framework-dependent single file (needs the .NET 10 Desktop Runtime)
rem   build.bat self-contained  bundles the runtime (bigger, needs nothing installed)
setlocal
rem pushd, not cd /d: started from a \\server\share path, cd /d can't enter it and
rem cmd carries on in C:\Windows; pushd maps the share to a drive letter.
pushd "%~dp0" || exit /b 1

set "SELFCONTAINED=false"
if /i "%~1"=="self-contained" set "SELFCONTAINED=true"

echo Running tests...
dotnet test tests\VoiceRecorder.Tests\VoiceRecorder.Tests.csproj -c Release --nologo -v quiet
if errorlevel 1 (
    echo.
    echo TESTS FAILED - nothing was published.
    goto :fail
)

echo.
echo Publishing (self-contained=%SELFCONTAINED%)...
dotnet publish src\VoiceRecorder\VoiceRecorder.csproj -c Release -r win-x64 --self-contained %SELFCONTAINED% -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish --nologo -v quiet
if errorlevel 1 (
    echo.
    echo PUBLISH FAILED.
    goto :fail
)

copy /y publish\VoiceRecorder.exe VoiceRecorder.exe >nul
if errorlevel 1 (
    echo.
    echo COPY FAILED - is VoiceRecorder.exe running? The new one is in publish\.
    goto :fail
)
echo.
echo Built %~dp0VoiceRecorder.exe
popd
endlocal
exit /b 0

:fail
popd
endlocal
exit /b 1
