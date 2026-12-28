@echo off
setlocal EnableExtensions EnableDelayedExpansion
pushd "%~dp0" || exit /b 1

rem The original capture timer was build 10. Both programs share one sequence.
set "latest=10"
for %%P in (ThermoCareCamera ThermoCareSentinel) do (
    for /f "delims=" %%F in ('dir /b /a-d %%P-v*.exe 2^>nul ^| findstr /ri "^%%P-v[1-9][0-9]*\.exe$"') do (
        set "stem=%%~nF"
        set "version=!stem:%%P-v=!"
        if !version! gtr !latest! set "latest=!version!"
    )
)
set /a next=latest+1
set "output=ThermoCareCamera-v%next%.exe"
set "sources=Remote.cs Video.cs"
if /i "%~1"=="monitor" (
    set "output=ThermoCareSentinel-v%next%.exe"
    set "sources=Monitor\*.cs"
    rem Windows text recognition reads TopView's temperature scale (RoomTemperature.cs).
    set "sources=/r:"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.dll" /r:"%WINDIR%\System32\WinMetadata\Windows.Foundation.winmd" /r:"%WINDIR%\System32\WinMetadata\Windows.Media.winmd" /r:"%WINDIR%\System32\WinMetadata\Windows.Graphics.winmd" /r:"%WINDIR%\System32\WinMetadata\Windows.Storage.winmd" /r:"%WINDIR%\System32\WinMetadata\Windows.Globalization.winmd" Monitor\*.cs"
)
if exist "%output%" goto failed
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /out:"%output%" %sources%
if errorlevel 1 goto failed
echo Built %output%
popd
exit /b 0

:failed
popd
exit /b 1
