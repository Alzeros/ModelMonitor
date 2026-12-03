@echo off
rem ModelMonitor 应用化安装:补产物 + 编译托盘 + 建桌面快捷方式(一次性)
rem 日常启动用桌面 ModelMonitor 图标;改前端代码后先 npm run build,再托盘「打开界面」
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\install-app.ps1"
echo.
pause
