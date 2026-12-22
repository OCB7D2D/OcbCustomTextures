@echo off

SET NAME=OcbCustomTextures

if not exist build\ (
  mkdir build
)

if exist build\%NAME%\ (
  echo remove existing directory
  rmdir build\%NAME% /S /Q
)

mkdir build\%NAME%

SET VERSION=snapshot

if not "%1"=="" (
  SET VERSION=%1
)

echo create %VERSION%

xcopy *.xml build\%NAME%\
if errorlevel 1 exit /B %ERRORLEVEL%
xcopy *.md build\%NAME%\
if errorlevel 1 exit /B %ERRORLEVEL%
xcopy Docs build\%NAME%\Docs\ /S /I
if errorlevel 1 exit /B %ERRORLEVEL%
xcopy Screens build\%NAME%\Screens\ /S /I
if errorlevel 1 exit /B %ERRORLEVEL%
xcopy *.dll build\%NAME%\
if errorlevel 1 exit /B %ERRORLEVEL%
xcopy Config build\%NAME%\Config\ /S
if errorlevel 1 exit /B %ERRORLEVEL%
xcopy Resources build\%NAME%\Resources\ /S
if errorlevel 1 exit /B %ERRORLEVEL%
if exist UIAtlases\ xcopy UIAtlases build\%NAME%\UIAtlases\ /S
if exist UIAtlases\ if errorlevel 1 exit /B %ERRORLEVEL%

cd build
echo Packaging %NAME%-%VERSION%-V3.4.zip
powershell Compress-Archive %NAME% %NAME%-%VERSION%-V3.4.zip -Force -ErrorAction Stop
SET RV=%ERRORLEVEL%
cd ..

if not defined CI pause
exit /B %RV%
