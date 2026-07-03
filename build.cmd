@echo off
REM ============================================================================
REM  Build KillFeed.dll with the Roslyn C# compiler directly (no .NET SDK on
REM  this machine). With a .NET SDK you can use:
REM      dotnet build KillFeed.csproj -c Release
REM ============================================================================
setlocal

set CSC="C:\Program Files\Microsoft Visual Studio\2022\Preview\MSBuild\Current\Bin\Roslyn\csc.exe"
set UM=D:\SteamLibrary\steamapps\common\Unturned\Unturned_Data\Managed
set RD=D:\SteamLibrary\steamapps\common\Unturned\Extras\Rocket.Unturned
set FW=C:\Windows\Microsoft.NET\Framework64\v4.0.30319

if not exist "%~dp0bin" mkdir "%~dp0bin"

%CSC% /nologo /noconfig /nostdlib+ /target:library /langversion:latest /optimize+ ^
  /out:"%~dp0bin\KillFeed.dll" ^
  /reference:"%FW%\mscorlib.dll" ^
  /reference:"%FW%\System.dll" ^
  /reference:"%FW%\System.Core.dll" ^
  /reference:"%FW%\System.Xml.dll" ^
  /reference:"%FW%\System.Data.dll" ^
  /reference:"%FW%\System.Drawing.dll" ^
  /reference:"%UM%\netstandard.dll" ^
  /reference:"%UM%\Assembly-CSharp.dll" ^
  /reference:"%UM%\UnityEngine.dll" ^
  /reference:"%UM%\UnityEngine.CoreModule.dll" ^
  /reference:"%UM%\com.rlabrecque.steamworks.net.dll" ^
  /reference:"%RD%\Rocket.API.dll" ^
  /reference:"%RD%\Rocket.Core.dll" ^
  /reference:"%RD%\Rocket.Unturned.dll" ^
  /reference:"%~dp0libs\MySql.Data.dll" ^
  /reference:"%~dp0libs\SixLabors.ImageSharp.dll" ^
  /reference:"%~dp0libs\System.Memory.dll" ^
  "%~dp0KillFeed.cs" "%~dp0KillFeedConfiguration.cs" "%~dp0MapRender.cs" ^
  "%~dp0CommandKillFeedTest.cs" "%~dp0CommandTestKillWebhooks.cs" "%~dp0CommandTpKill.cs" "%~dp0AssemblyInfo.cs"

if errorlevel 1 ( echo BUILD FAILED & exit /b 1 )

if not exist "%~dp0dist" mkdir "%~dp0dist"
copy /Y "%~dp0bin\KillFeed.dll" "%~dp0dist\KillFeed.dll" >nul
copy /Y "%~dp0libs\MySql.Data.dll" "%~dp0dist\MySql.Data.dll" >nul
copy /Y "%~dp0libs\SixLabors.ImageSharp.dll" "%~dp0dist\SixLabors.ImageSharp.dll" >nul
copy /Y "%~dp0libs\System.Text.Encoding.CodePages.dll" "%~dp0dist\System.Text.Encoding.CodePages.dll" >nul
echo.
echo Built: dist\KillFeed.dll
endlocal
