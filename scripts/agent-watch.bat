@echo off
rem ===========================================================================
rem  UsiRemoteAgent watchdog (spec.md section 12: manual startup, optional)
rem
rem  USAGE: put this file next to UsiRemoteAgent.exe and remoteagent.json,
rem         then double-click it. Direct exe startup works too (no restart).
rem
rem  RESTART POLICY (UsiRemoteAgent exit codes):
rem      0 = normal shutdown (Ctrl+C) -> watchdog STOPS
rem      1 = crash                    -> restart after 3 s
rem      2 = config error             -> STOP, do not loop
rem
rem  HOW TO STOP: Ctrl+C in this window. The agent shuts down gracefully
rem         (collecting engines first), then answer Y to the batch prompt.
rem         Answering N is harmless here (exit code 0 falls through to :end).
rem ===========================================================================
setlocal
cd /d %~dp0

:loop
UsiRemoteAgent.exe
rem NOTE: a space before >> is mandatory, else "code 1>>x.log" = handle redirect
echo [%date% %time%] UsiRemoteAgent exited with code %ERRORLEVEL%  >> watchdog.log

if errorlevel 2 (
    echo [watchdog] CONFIG ERROR - fix remoteagent.json and start this batch again.
    pause
    exit /b 2
)
if "%ERRORLEVEL%"=="0" goto end

echo [%date% %time%] abnormal exit, restarting in 3 s ... >> watchdog.log
timeout /t 3 >nul
goto loop

:end
echo [%date% %time%] normal shutdown. watchdog stopped. >> watchdog.log
endlocal