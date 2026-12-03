@echo off
rem ModelMonitor 应用化安装:补产物 + 编译托盘 + 建桌面快捷方式(一次性)
rem 日常启动用桌面 ModelMonitor 图标;开发/重建前端用 start-app.bat
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\install-app.ps1"
echo.
pause
