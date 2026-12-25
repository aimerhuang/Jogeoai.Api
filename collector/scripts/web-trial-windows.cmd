@echo off
setlocal
cd /d "%~dp0.." || exit /b 1
set "root=%LOCALAPPDATA%\Jogeoai\web-node"
if not exist "%root%\web.cmd" goto missing
if not exist "%root%\runtime\node.exe" goto missing
set "WEB_NODE_DATA_DIR=%root%\data"
set "CAMOUFOX_INSTALL_DIR=%root%\camoufox"
set "PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1"
rem No arguments: manual login only, one profile at a time. Never start serve.
set "target="
if "%~1"=="" goto login
for %%P in (doubao qwen tencent_yuanbao kimi zhipu_qingyan ernie) do if "%~1"=="%%P" set "target=%%P"
if not defined target goto usage
if not "%~3"=="" goto usage
if "%~2"=="" goto check
if not "%~2"=="--send" goto usage
"%root%\runtime\node.exe" --import tsx apps/collector/src/web-collect.ts trial %target% %target%-01 --send
exit /b %errorlevel%
:check
"%root%\runtime\node.exe" --import tsx apps/collector/src/web-collect.ts trial %target% %target%-01
exit /b %errorlevel%
:login
echo Manual sign-in only. No questions or server tasks. Complete login in the browser,
echo then return here and press Enter to save and close the window.
for %%P in (doubao qwen tencent_yuanbao kimi zhipu_qingyan ernie) do (
  choice /C YNQ /M "Open %%P for manual sign-in? Y=open, N=skip, Q=quit"
  if errorlevel 3 exit /b 0
  if not errorlevel 1 exit /b 1
  if not errorlevel 2 call "%root%\web.cmd" login %%P
)
exit /b 0
:missing
echo Windows web-node installation not found.
exit /b 1
:usage
echo Usage: web-trial-windows.cmd [platform [--send]]
exit /b 2
