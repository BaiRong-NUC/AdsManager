@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
title AdsManager SDK Monitor
cd /d "%~dp0"
set "PYTHONUTF8=1"
set "PYTHONDONTWRITEBYTECODE=1"

rem 优先使用 AdsManager 的现有解释器, 工具独立复制后可使用系统 Python.
if exist "..\..\TMP\EcpmEnv\Scripts\python.exe" (
    "..\..\TMP\EcpmEnv\Scripts\python.exe" -B monitor.py %*
    goto end
)
python -c "import sys; sys.exit(sys.version_info < (3,10))" >nul 2>&1
if not errorlevel 1 (
    python -B monitor.py %*
    goto end
)
py -3 -c "import sys; sys.exit(sys.version_info < (3,10))" >nul 2>&1
if not errorlevel 1 (
    py -3 -B monitor.py %*
    goto end
)
echo 请先安装 Python 3.10 或更高版本, 并将 Python 加入 PATH.
pause
exit /b 1

:end
if errorlevel 1 pause
endlocal
