@echo off
rem ---------------------------------------------------------------------------
rem Publishes a GitHub release of Voice Recorder (Windows) at
rem   https://github.com/inhahe/DesktopVoiceRecorder
rem
rem   release.bat           checks, tests, builds and publishes
rem   release.bat dry-run   the same up to publishing; leaves the exes in dist\
rem                         and shows the release notes
rem
rem  * The version is <Version> in Directory.Build.props, the app's single source
rem    of truth, and the tag is v<Version>. If a release with that tag exists,
rem    nothing is published: bump the version first (see CLAUDE.md).
rem  * The tag goes on the commit the exes are built from, which must be the one
rem    on GitHub: uncommitted changes to tracked files, or a branch that isn't
rem    pushed, stop the script, and each exe's version stamp must name that commit.
rem  * Runs the tests, then builds two single-file exes of the same app:
rem      VoiceRecorder.exe    .NET built in: runs on any 64-bit Windows 10 or 11
rem      VoiceRecorderNF.exe  "no framework": far smaller, but needs the .NET 10
rem                           Desktop Runtime (x64); when that is missing, Windows
rem                           says so on start and offers its download page
rem  * The release notes say which to pick, then list the commit subjects since
rem    the previous release.
rem
rem Needs the .NET 10 SDK, git, and the GitHub CLI (gh), logged in (gh auth login).
rem ---------------------------------------------------------------------------
setlocal EnableExtensions EnableDelayedExpansion
rem pushd, not cd /d: started from a \\server\share path, cd /d can't enter it and
rem cmd carries on in C:\Windows; pushd maps the share to a drive letter.
pushd "%~dp0" || exit /b 1

set "REPO=inhahe/DesktopVoiceRecorder"
set "STAGE=%CD%\dist"
set "NOTES=%TEMP%\voicerecorder-release-notes-%RANDOM%.md"
set "DRYRUN="
if /i "%~1"=="dry-run" set "DRYRUN=1"
if not "%~1"=="" if not defined DRYRUN (echo Usage: release.bat [dry-run] & goto :err)
rem The folder may be on a share whose files another account owns, where git refuses
rem to work unless safe.directory names it: this names it for the script's own calls.
set "HERE=%CD:\=/%"
set GIT=git -c "safe.directory=%HERE%"

rem --- tools -------------------------------------------------------------------
for %%t in (git dotnet gh) do (
    where %%t >nul 2>&1 || (echo ERROR: %%t isn't on PATH. & goto :err)
)
gh auth status >nul 2>&1 || (echo ERROR: the GitHub CLI isn't logged in: run gh auth login. & goto :err)

rem --- the version and its tag -------------------------------------------------
set "VER="
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "$v = ([xml](Get-Content -Raw 'Directory.Build.props')).Project.PropertyGroup.Version; if ($v -match '^\d+\.\d+\.\d+$') { $v }"`) do set "VER=%%v"
if not defined VER (echo ERROR: Directory.Build.props has no x.y.z ^<Version^>. & goto :err)
set "TAG=v%VER%"
echo Repo: %REPO%    Version: %VER%    Tag: %TAG%

gh repo view "%REPO%" >nul 2>&1 || (echo ERROR: github.com/%REPO% can't be reached. & goto :err)
gh release view "%TAG%" -R "%REPO%" >nul 2>&1
if not errorlevel 1 (
    echo.
    echo A release for %TAG% already exists: https://github.com/%REPO%/releases/tag/%TAG%
    echo Bump ^<Version^> in Directory.Build.props ^(see CLAUDE.md^) to publish again.
    goto :err
)

rem --- the commit to tag: committed, and on GitHub -----------------------------
rem Checked with a plain call first: a for /f below can't see git fail, and would
rem take no output for "nothing to report".
%GIT% rev-parse --verify -q HEAD >nul || (echo ERROR: git can't read the repository here. & goto :err)
set "DIRTY="
for /f "delims=" %%s in ('%GIT% status --porcelain --untracked-files^=no') do set "DIRTY=1"
if defined DIRTY (echo ERROR: tracked files have uncommitted changes: commit them first. & goto :err)
for /f %%h in ('%GIT% rev-parse HEAD') do set "SHA=%%h"
for /f %%b in ('%GIT% rev-parse --abbrev-ref HEAD') do set "BRANCH=%%b"
%GIT% fetch -q --tags origin || (echo ERROR: can't fetch from GitHub. & goto :err)
set "REMOTE="
for /f %%r in ('%GIT% ls-remote origin "refs/heads/%BRANCH%"') do set "REMOTE=%%r"
if not defined REMOTE (echo ERROR: %BRANCH% isn't on GitHub: push it first. & goto :err)
if not "%REMOTE%"=="%SHA%" (echo ERROR: %BRANCH% is at %SHA% here but %REMOTE% on GitHub: push it first. & goto :err)
set "PREV="
for /f %%t in ('%GIT% describe --tags --abbrev^=0 --match "v*" HEAD 2^>nul') do set "PREV=%%t"

rem --- test and build ------------------------------------------------------------
echo.
echo === Testing ===
dotnet test tests\VoiceRecorder.Tests\VoiceRecorder.Tests.csproj -c Release --nologo -v quiet || (echo ERROR: the tests failed. & goto :err)

if exist "%STAGE%" rmdir /s /q "%STAGE%"
echo.
echo === Building VoiceRecorder.exe, with .NET built in ===
dotnet publish src\VoiceRecorder\VoiceRecorder.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%STAGE%\full" --nologo -v quiet || goto :err
echo.
echo === Building VoiceRecorderNF.exe, for the .NET 10 Desktop Runtime ===
dotnet publish src\VoiceRecorder\VoiceRecorder.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "%STAGE%\nf" --nologo -v quiet || goto :err
copy /y "%STAGE%\full\VoiceRecorder.exe" "%STAGE%\VoiceRecorder.exe" >nul || goto :err
copy /y "%STAGE%\nf\VoiceRecorder.exe" "%STAGE%\VoiceRecorderNF.exe" >nul || goto :err

rem Each exe names the commit it was built from (<Version>+<commit>): it must be the one tagged.
for %%f in (VoiceRecorder.exe VoiceRecorderNF.exe) do (
    set "STAMP="
    for /f "usebackq delims=" %%p in (`powershell -NoProfile -Command "(Get-Item -LiteralPath '%STAGE%\%%f').VersionInfo.ProductVersion"`) do set "STAMP=%%p"
    if not "!STAMP!"=="%VER%+%SHA%" (echo ERROR: %%f is stamped !STAMP!, not %VER%+%SHA%. & goto :err)
    for %%s in ("%STAGE%\%%f") do echo %%f: %%~zs bytes, %VER%+%SHA%
)

rem --- the release notes ---------------------------------------------------------
> "%NOTES%" (
    echo Voice Recorder for Windows, version %VER%.
    echo.
    echo Two downloads of the same app; pick one:
    echo.
    echo - **VoiceRecorder.exe** has .NET built in: download it and run it, with nothing to install. It is the bigger one.
    echo - **VoiceRecorderNF.exe** ^(NF: no framework^) is much smaller, but needs the **.NET 10 Desktop Runtime** for x64. If that isn't installed, Windows says so when the app starts and offers to open its download page, https://dotnet.microsoft.com/download/dotnet/10.0 ^(choose the .NET Desktop Runtime, x64^).
    echo.
    echo Both need 64-bit Windows 10 or 11, and both keep their settings in the same place, so you can switch from one to the other.
    echo.
    if defined PREV (echo Changes since !PREV!:) else (echo The first release of the Windows app.)
    echo.
)
if defined PREV %GIT% log --no-merges --format="- %%s" %PREV%..HEAD >> "%NOTES%"

if defined DRYRUN (
    echo.
    echo === Dry run: nothing published. The release notes would be: ===
    type "%NOTES%"
    echo.
    echo The exes are in %STAGE%.
    del /q "%NOTES%"
    popd
    endlocal
    exit /b 0
)

rem --- publish -------------------------------------------------------------------
echo.
echo === Publishing %TAG% ===
gh release create "%TAG%" -R "%REPO%" --target "%SHA%" --title "Voice Recorder %TAG%" --notes-file "%NOTES%" "%STAGE%\VoiceRecorder.exe" "%STAGE%\VoiceRecorderNF.exe" || goto :err
%GIT% fetch -q --tags origin
del /q "%NOTES%"
rmdir /s /q "%STAGE%"
echo.
echo Published: https://github.com/%REPO%/releases/tag/%TAG%
popd
endlocal
exit /b 0

:err
echo.
echo RELEASE ABORTED.
if exist "%NOTES%" del /q "%NOTES%"
popd
endlocal
exit /b 1
