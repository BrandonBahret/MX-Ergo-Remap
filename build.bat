@echo off
setlocal
cd /d "%~dp0"

set "PROJECT=src\ErgoControl\ErgoControl.csproj"
set "OUTPUT=src\ErgoControl\bin\Release\net8.0-windows\ErgoControl.exe"

where dotnet >nul 2>nul
if errorlevel 1 goto NoDotnet

dotnet --list-sdks | findstr /b "8." >nul
if errorlevel 1 goto NoSdk

if not exist "%PROJECT%" goto NoProject
if not exist "assets\front.png" goto NoMouseImage

echo.
echo Building ErgoControl...
dotnet build "%PROJECT%" -c Release
if errorlevel 1 (
  echo.
  echo BUILD FAILED. Review the compiler errors above.
  pause
  exit /b 1
)

if not exist "%OUTPUT%" goto OutputMissing

echo.
echo BUILD SUCCEEDED
echo Executable: "%CD%\%OUTPUT%"
echo.
pause
exit /b 0

:NoDotnet
echo ERROR: dotnet.exe was not found on PATH.
echo Install the .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0
pause
exit /b 1

:NoSdk
echo ERROR: The .NET 8 SDK was not found.
echo Install the .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0
pause
exit /b 1

:NoProject
echo ERROR: The project file was not found:
echo %PROJECT%
pause
exit /b 1

:OutputMissing
echo ERROR: Build returned success, but the expected EXE was not found:
echo %OUTPUT%
pause
exit /b 1

:NoMouseImage
echo ERROR: assets\front.png was not found.
pause
exit /b 1
