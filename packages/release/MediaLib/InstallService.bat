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
setlocal
cd /d "%~dp0"
pause
sc.exe create MediaLib binPath= "\"%~dp0\MediaLib.exe\"" start= auto displayname= "MediaLib"
pause
reg add "HKLM\SYSTEM\CurrentControlSet\Services\MediaLib" /v Environment /t REG_MULTI_SZ /d "MEDIALIB_AS_SERVICE=true" /f
pause
reg add "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" /v MediaLibTray /t REG_SZ /d "\"%~dp0MediaLibTray.exe\"" /f
echo 已注册 MediaLib 托盘程序随登录启动
if exist "%~dp0MediaLibTray.exe" (
    start "" "%~dp0MediaLibTray.exe"
    echo 已启动 MediaLib 托盘程序
) else (
    echo 警告：未找到 MediaLibTray.exe，本次未启动托盘
)
pause
