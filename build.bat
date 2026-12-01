@echo off
setlocal
cd /d "%~dp0"

set "PROJECT=ErgoControl.csproj"
set "OUTPUT=bin\Release\net8.0-windows\ErgoControl.exe"

where dotnet >nul 2>nul
if errorlevel 1 goto NoDotnet

dotnet --list-sdks | findstr /b "8." >nul
if errorlevel 1 goto NoSdk

REM Generate a clean project file so the local mouse image is copied beside the EXE.
>"%PROJECT%" echo ^<Project Sdk="Microsoft.NET.Sdk"^>
>>"%PROJECT%" echo   ^<PropertyGroup^>
>>"%PROJECT%" echo     ^<OutputType^>WinExe^</OutputType^>
>>"%PROJECT%" echo     ^<TargetFramework^>net8.0-windows^</TargetFramework^>
>>"%PROJECT%" echo     ^<UseWindowsForms^>true^</UseWindowsForms^>
>>"%PROJECT%" echo     ^<EnableWindowsTargeting^>true^</EnableWindowsTargeting^>
>>"%PROJECT%" echo     ^<ImplicitUsings^>enable^</ImplicitUsings^>
>>"%PROJECT%" echo     ^<Nullable^>enable^</Nullable^>
>>"%PROJECT%" echo     ^<AssemblyName^>ErgoControl^</AssemblyName^>
>>"%PROJECT%" echo   ^</PropertyGroup^>
>>"%PROJECT%" echo   ^<ItemGroup^>
>>"%PROJECT%" echo     ^<Content Include="front.png"^>^<CopyToOutputDirectory^>PreserveNewest^</CopyToOutputDirectory^>^</Content^>
>>"%PROJECT%" echo   ^</ItemGroup^>
>>"%PROJECT%" echo ^</Project^>

if not exist "Program.cs" goto NoSource
if not exist "HidppDevice.cs" goto NoHidppSource
if not exist "front.png" goto NoMouseImage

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

:NoSource
echo ERROR: Program.cs was not found beside build.bat.
pause
exit /b 1


:OutputMissing
echo ERROR: Build returned success, but the expected EXE was not found:
echo %OUTPUT%
pause
exit /b 1

:NoMouseImage
echo ERROR: front.png was not found beside Program.cs and build.bat.
echo Copy the existing 742x960 MX Ergo image into this folder.
pause
exit /b 1

:NoHidppSource
echo ERROR: HidppDevice.cs was not found beside Program.cs and build.bat.
pause
exit /b 1
