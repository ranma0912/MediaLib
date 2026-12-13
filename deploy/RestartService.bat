@echo off
:: 1) 判断是否已是管理员（fltmc 非管理员会失败）
fltmc >nul 2>&1 || (
    :: 2) 未提权：以管理员身份重新启动本脚本，会弹 UAC
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    if errorlevel 1 echo 提权被取消或失败
    exit /b
)
echo 已获得管理员权限
echo Running with administrator privileges
pause
cd /d "%~dp0"
sc stop MediaLib
pause
sc start MediaLib
pause
