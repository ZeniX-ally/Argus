@echo off
rem 热升级向导经 explorer 分离执行本批处理（门禁加固：向导侧命令行只有字面量 + 纯路径；
rem explorer 经 COM 委托不继承环境变量，动态值改由 deploy_params.cmd / deploy_switch.cmd
rem 交接——两文件由向导以 set "VAR=值" 形式生成，对合法 Windows 路径注入安全）。
rem 输出重定向到 %ARGUS_DEPLOY_OUT%，退出码写 %ARGUS_DEPLOY_DONE% 供向导轮询。
call "%~dp0deploy_params.cmd"
call "%~dp0deploy_switch.cmd"
powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0deploy_update.ps1" -Zip "%ARGUS_DEPLOY_ZIP%" -Target "%ARGUS_DEPLOY_TARGET%" -ExcludePid %ARGUS_DEPLOY_PID% %ARGUS_DEPLOY_SWITCH% > "%ARGUS_DEPLOY_OUT%" 2>&1
>"%ARGUS_DEPLOY_DONE%" echo %ERRORLEVEL%
exit /b %ERRORLEVEL%
