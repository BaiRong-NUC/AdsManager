@echo off
chcp 65001 >nul
rem 从任意工作目录进入同一启动脚本, 解释器与端口只在子目录维护.
"%~dp0AdsMonitor\start.bat" %*
