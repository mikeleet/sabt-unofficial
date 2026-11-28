@echo off
:: SABT plugin build helper (unofficial fork)
::   build.bat            build Release into bin\Release (does NOT touch SimHub)
::   build.bat deploy     build, then copy DLL/PDB/Languages into SimHub (SimHub must be closed)
setlocal enabledelayedexpansion
cd /d "%~dp0"

if not defined SIMHUB_INSTALL_PATH (
    if exist "C:\Program Files (x86)\SimHub\SimHub.Plugins.dll" (
        set "SIMHUB_INSTALL_PATH=C:\Program Files (x86)\SimHub"
    ) else (
        echo [ERROR] SIMHUB_INSTALL_PATH is not set and SimHub was not found in the default location.
        exit /b 1
    )
)
if not exist "%SIMHUB_INSTALL_PATH%\SimHub.Plugins.dll" (
    echo [ERROR] SimHub.Plugins.dll not found in "%SIMHUB_INSTALL_PATH%".
    exit /b 1
)
echo [OK] SimHub references: %SIMHUB_INSTALL_PATH%

:: Locate MSBuild via vswhere (VS 2019/2022/18 and Build Tools)
set "MSBUILD="
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if exist "%VSWHERE%" (
    for /f "usebackq delims=" %%I in (`"%VSWHERE%" -latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\MSBuild.exe`) do (
        if not defined MSBUILD set "MSBUILD=%%I"
    )
)
if not defined MSBUILD (
    for %%P in (
        "%ProgramFiles%\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe"
        "%ProgramFiles%\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
        "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
    ) do if not defined MSBUILD if exist %%P set "MSBUILD=%%~P"
)
if not defined MSBUILD (
    echo [ERROR] MSBuild not found. Install Visual Studio or the VS Build Tools.
    exit /b 1
)
echo [OK] MSBuild: !MSBUILD!

echo [1/2] Restoring NuGet packages (packages.config into .\packages)...
"!MSBUILD!" User.ActiveBeltTensioner.csproj /t:Restore /p:RestorePackagesConfig=true /p:SolutionDir="%~dp0\" /v:m /nologo
if errorlevel 1 (
    echo [ERROR] Restore failed.
    exit /b 1
)

echo [2/2] Building Release (post-build copy to SimHub disabled)...
"!MSBUILD!" User.ActiveBeltTensioner.csproj /t:Build /p:Configuration=Release /p:PostBuildEvent= /p:SolutionDir="%~dp0\" /v:m /nologo
if errorlevel 1 (
    echo [ERROR] Build failed.
    exit /b 1
)
if not exist "bin\Release\User.ActiveBeltTensioner.dll" (
    echo [ERROR] Output DLL missing: bin\Release\User.ActiveBeltTensioner.dll
    exit /b 1
)
echo [OK] Built: %~dp0bin\Release\User.ActiveBeltTensioner.dll

if /i not "%~1"=="deploy" goto :done

tasklist /FI "IMAGENAME eq SimHubWPF.exe" 2>NUL | find /I "SimHubWPF.exe" >NUL
if not errorlevel 1 (
    echo [ERROR] SimHub is running. Close it first; the DLL cannot be replaced while it is loaded.
    exit /b 1
)
if not exist "backups" mkdir "backups"
if exist "%SIMHUB_INSTALL_PATH%\User.ActiveBeltTensioner.dll" copy /Y "%SIMHUB_INSTALL_PATH%\User.ActiveBeltTensioner.dll" "backups\" >nul
if exist "%SIMHUB_INSTALL_PATH%\User.ActiveBeltTensioner.pdb" copy /Y "%SIMHUB_INSTALL_PATH%\User.ActiveBeltTensioner.pdb" "backups\" >nul
copy /Y "bin\Release\User.ActiveBeltTensioner.dll" "%SIMHUB_INSTALL_PATH%\" >nul || exit /b 1
if exist "bin\Release\User.ActiveBeltTensioner.pdb" copy /Y "bin\Release\User.ActiveBeltTensioner.pdb" "%SIMHUB_INSTALL_PATH%\" >nul
xcopy /Y /Q /I "Languages\*.resx" "%SIMHUB_INSTALL_PATH%\Languages\" >nul
echo [OK] Deployed to %SIMHUB_INSTALL_PATH% (previous DLL in .\backups)

:done
endlocal
exit /b 0
