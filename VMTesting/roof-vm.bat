@echo off
setlocal
set "SCRIPT_DIR=%~dp0"
for %%D in ("%~dp0..\Src") do set "SRC_DIR=%%~fD"
if not "%~4"=="" goto :usage
set "action=%~1"
set "arch=%~2"
set "test_option=%~3"
if "%arch%"=="--test" (
    if not "%~3"=="" goto :usage
    set "arch="
    set "test_option=--test"
)
if defined test_option (
    if not "%test_option%"=="--test" goto :usage
    if not "%action%"=="run-engine" if not "%action%"=="run-engine-full" goto :usage
)
if "%arch%"=="" (
    set "arch=amd64"
    if "%action%"=="compile-pf" set "arch=arm64"
    if "%action%"=="run-engine-full" set "arch=arm64"
)
if "%arch%"=="x64" set "arch=amd64"
if "%arch%"=="amd64" (
    set "rid=linux-x64"
) else if "%arch%"=="arm64" (
    set "rid=linux-arm64"
) else (
    goto :usage
)

if "%action%"=="build-compile" goto :build-compile
if "%action%"=="build-runtime" goto :build-runtime
if "%action%"=="run-engine" goto :run-engine
if "%action%"=="run-engine-full" goto :run-engine

set "project=Roof.Engine"
set "config="
if "%action%"=="compile-engine" set "config=-c DEBUG"
if "%action%"=="compile-engine-ia" set "config=-c IA"
if "%action%"=="compile-engine-beta" set "config=-c BETA"
if "%action%"=="compile-engine-release" set "config=-c RELEASE"
if defined config goto :publish
if "%action%"=="compile-clienttestconsole" (
    set "project=Roof.ClientTestConsole"
    goto :publish
)
if "%action%"=="compile-pf" (
    if not "%arch%"=="arm64" goto :usage
    set "project=Roof.PathFinder"
    goto :publish
)
goto :usage

:build-compile
docker build --platform linux/%arch% -t roof-compile-%arch% -f "%SCRIPT_DIR%compile_%arch%.dockerfile" "%SCRIPT_DIR%."
exit /b %errorlevel%

:build-runtime
if "%arch%"=="amd64" (
    docker build --platform linux/amd64 -t roof-runtime-amd64 -f "%SCRIPT_DIR%runtime_amd64.dockerfile" "%SCRIPT_DIR%."
) else (
    docker build --platform linux/arm64 -t roof-runtime -f "%SCRIPT_DIR%runtime.dockerfile" "%SCRIPT_DIR%."
)
exit /b %errorlevel%

:publish
set "output=%SRC_DIR%\%project%\VM_PUBLISHED_ARTIFACTS"
if "%arch%"=="amd64" set "output=%SRC_DIR%\VM_PUBLISHED_ARTIFACTS\linux-x64\%project%"
docker run --rm --platform linux/%arch% ^
    -v "%SRC_DIR%:/hostSrc:ro" -v "%output%:/VM_PUBLISHED_ARTIFACTS" ^
    roof-compile-%arch% %project%/%project%.csproj %config% -r %rid%
exit /b %errorlevel%

:run-engine
if defined test_option goto :test-engine
if "%arch%"=="arm64" goto :run-pi
if "%action%"=="run-engine-full" goto :usage
docker run --rm --platform linux/amd64 --name roof-runtime-amd64 ^
    --cap-drop ALL --security-opt no-new-privileges ^
    -p 127.0.0.1:8671:8671/tcp -p 127.0.0.1:6969:6969/udp ^
    --mount "type=bind,src=%SRC_DIR%\VM_PUBLISHED_ARTIFACTS\linux-x64\Roof.Engine,dst=/engine,readonly" ^
    -v roof-engine-amd64:/roof roof-runtime-amd64
exit /b %errorlevel%

:test-engine
set "options=--rm --network none --platform linux/%arch% --name roof-test-%arch% -e ROOF_VM_TEST=1 -v roof-test-%arch%:/roof"
if "%arch%"=="arm64" goto :test-pi
if not "%action%"=="run-engine" goto :usage
set "output=%SRC_DIR%\VM_PUBLISHED_ARTIFACTS\linux-x64"
docker run %options% --cap-drop ALL --security-opt no-new-privileges ^
    --tmpfs /etc/Roof:uid=1654,gid=1654,mode=0700 ^
    --tmpfs /srv/roof:uid=1654,gid=1654,mode=0700 ^
    -v "%output%\Roof.Engine:/engine:ro" -v "%output%\Roof.ClientTestConsole:/client:ro" ^
    --entrypoint /bin/bash roof-runtime-amd64 /usr/local/bin/roof-vm --test
exit /b %errorlevel%

:test-pi
if not "%action%"=="run-engine-full" goto :usage
docker run %options% -d --privileged --hostname roof-test --add-host roof-test:127.0.0.1 --tmpfs /run --tmpfs /run/lock ^
    --mount "type=bind,src=%SRC_DIR%\Roof.Engine\VM_PUBLISHED_ARTIFACTS\Roof.Engine,dst=/engine/Roof.Engine,readonly" ^
    -v "%SRC_DIR%\Roof.ClientTestConsole\VM_PUBLISHED_ARTIFACTS:/client:ro" ^
    -v roof-test-arm64-keys:/etc/Roof -v roof-test-arm64-storage:/srv/roof roof-runtime
if errorlevel 1 exit /b 1
docker exec roof-test-arm64 /bin/bash /usr/local/bin/roof-vm --test arm64
set "result=%errorlevel%"
docker stop roof-test-arm64 >nul
exit /b %result%

:run-pi
docker network inspect roof-vm-net >nul 2>&1
if errorlevel 1 (
    docker network create --driver bridge --subnet=192.168.0.0/24 --gateway=192.168.0.1 roof-vm-net
    if errorlevel 1 exit /b 1
)
set "options=--platform linux/arm64 --privileged --rm --network roof-vm-net -p 8671:8671/tcp -p 22:22/tcp -p 6969:6969/udp -p 8671:8671/udp"
if "%action%"=="run-engine-full" (
    docker run %options% -d --name roof-runtimeVM --ip 192.168.0.254 -v "%SRC_DIR%\Roof.Engine\VM_PUBLISHED_ARTIFACTS:/roof" roof-runtime
    if errorlevel 1 exit /b 1
    docker exec -it roof-runtimeVM /bin/bash -c "sudo ./Roof.Engine; exec /bin/bash"
) else (
    docker run %options% -it --ip 192.168.0.253 -v "%SRC_DIR%\Roof.Engine\VM_PUBLISHED_ARTIFACTS:/roof" roof-runtime /bin/bash -c "sudo ./Roof.Engine; exec /bin/bash"
)
exit /b %errorlevel%

:usage
echo Usage: %~nx0 ACTION [amd64^|x64^|arm64]
echo   build-compile, compile-clienttestconsole (default amd64)
echo   build-runtime, compile-engine[-ia^|-beta^|-release], run-engine (default amd64)
echo   compile-pf, run-engine-full (Raspberry Pi 5 / arm64 only)
echo   run-engine [amd64] --test, run-engine-full [arm64] --test
exit /b 1
