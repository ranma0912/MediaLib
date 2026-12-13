@echo off
setlocal

:: 1) 判断是否已是管理员（fltmc 非管理员会失败）
fltmc >nul 2>&1 || (
    :: 2) 未提权：以管理员身份重新启动本脚本，会弹 UAC
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    if errorlevel 1 echo Elevation cancelled or failed.
    exit /b 1
)

echo 已获得管理员权限
echo Running with administrator privileges.

:: 3) 提权后工作目录会被重置到 System32，先恢复
cd /d "%~dp0"

set "SVC=MediaLib"
set "SVCKEY=HKLM\SYSTEM\CurrentControlSet\Services\MediaLib"

:: 4) 服务本就不存在则直接收尾
sc.exe query "%SVC%" >nul 2>&1
if errorlevel 1 (
    echo Service "%SVC%" is not installed. Nothing to do.
    goto :cleanup
)

:: 5) 停止服务（sc stop 是异步的，轮询等到 STOPPED，最多 20 秒）
echo Stopping service "%SVC%" ...
sc.exe stop "%SVC%" >nul 2>&1
for /l %%i in (1,1,20) do (
    sc.exe query "%SVC%" | findstr /i "STOPPED" >nul && goto :stopped
    timeout /t 1 /nobreak >nul
)
echo WARNING: Service did not reach STOPPED within 20s.
:stopped

:: 6) 删除服务
echo Deleting service "%SVC%" ...
sc.exe delete "%SVC%" >nul
if errorlevel 1 (
    echo ERROR: Failed to delete service "%SVC%".
    pause
    exit /b 1
)

:cleanup
:: 7) 兜底清理注册表残留（删服务时 SCM 通常会一并移除该键）
reg delete "%SVCKEY%" /f >nul 2>&1
if not errorlevel 1 (
    echo Removed leftover registry key "%SVCKEY%".
) else (
    echo Registry key already gone or not present.
)

:: 8) 结束托盘进程（若正在运行），等待退出后再删启动项
taskkill /IM MediaLibTray.exe /F >nul 2>&1
if not errorlevel 1 (
    echo Stopped MediaLibTray.exe.
) else (
    echo MediaLibTray.exe was not running.
)
for /l %%i in (1,1,10) do (
    tasklist /FI "IMAGENAME eq MediaLibTray.exe" | findstr /i /C:"MediaLibTray.exe" >nul || goto :tray_stopped
    timeout /t 1 /nobreak >nul
)
:tray_stopped

:: 9) 移除托盘程序登录启动项
reg delete "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" /v MediaLibTray /f >nul 2>&1
if not errorlevel 1 (
    echo Removed MediaLib tray startup entry.
) else (
    echo Tray startup entry already gone or not present.
)

echo Unregistration completed.
pause
endlocal
exit /b 0