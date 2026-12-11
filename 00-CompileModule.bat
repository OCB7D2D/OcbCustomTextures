@echo off
setlocal

call MSB7D2D "%~dp0CustomTextures.csproj" /restore /p:Configuration=Release %*
set "BUILD_EXIT_CODE=%ERRORLEVEL%"
if "%BUILD_EXIT_CODE%"=="0" echo Successfully compiled CustomTextures.dll
if not defined CI if not "%GITHUB_ACTIONS%"=="true" pause
exit /B %BUILD_EXIT_CODE%
