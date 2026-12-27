@echo off
rem Installs the Outrider agent silently. Run it as administrator in full Windows, not in Windows PE.
rem   install.cmd          install, or upgrade, and enroll this PC
rem   install.cmd /image   install into a reference image; PCs deployed from the image enroll themselves
rem Exit codes: 0 success, 3010 success but a restart is needed, anything else is a failure.
setlocal EnableExtensions DisableDelayedExpansion
set "HERE=%~dp0"
set "IMAGE="
:options
if "%~1"=="" goto checks
if /i "%~1"=="/image" goto image
echo Unknown option: %1 1>&2
exit /b 87
:image
set "IMAGE=--image"
shift
goto options

:checks
reg query "HKLM\SYSTEM\CurrentControlSet\Control\MiniNT" >nul 2>&1
if not errorlevel 1 goto winpe
fltmc >nul 2>&1
if errorlevel 1 goto notadmin

rem A 32-bit imaging client reports itself as x86, so ask for the real system.
set "ARCH=%PROCESSOR_ARCHITECTURE%"
if defined PROCESSOR_ARCHITEW6432 set "ARCH=%PROCESSOR_ARCHITEW6432%"
set "PROGRAMS=%ProgramFiles%"
if defined ProgramW6432 set "PROGRAMS=%ProgramW6432%"
set "MSI=%HERE%beacon-agent-x64.msi"
if /i "%ARCH%"=="ARM64" set "MSI=%HERE%beacon-agent-arm64.msi"
if not exist "%MSI%" goto wrongarch
if not exist "%HERE%agent-config.json" goto noconfig

rem Another installation may be running during imaging (code 1618), so wait for it, up to 10 minutes.
set /a TRIES=0
:install
start "" /wait msiexec.exe /i "%MSI%" /qn /norestart /l*v "%SystemRoot%\Temp\beacon-agent-install.log"
set "RESULT=%ERRORLEVEL%"
if not "%RESULT%"=="1618" goto installed
set /a TRIES+=1
if %TRIES% GEQ 20 goto failed
ping -n 31 127.0.0.1 >nul
goto install
:installed
if "%RESULT%"=="1641" set "RESULT=3010"
if "%RESULT%"=="0" goto configure
if not "%RESULT%"=="3010" goto failed

:configure
"%PROGRAMS%\Beacon\Agent\beacon-agent.exe" configure "%HERE%agent-config.json" %IMAGE%
if errorlevel 1 exit /b 1
exit /b %RESULT%

:failed
echo Installation failed with code %RESULT%. See %SystemRoot%\Temp\beacon-agent-install.log 1>&2
exit /b %RESULT%
:winpe
echo This is Windows PE. Run this step after Windows has started. 1>&2
exit /b 1
:notadmin
echo Run this as administrator. 1>&2
exit /b 5
:wrongarch
echo This package has no agent for %ARCH% PCs. 1>&2
exit /b 1633
:noconfig
echo agent-config.json is missing. Extract the whole zip first. 1>&2
exit /b 2
