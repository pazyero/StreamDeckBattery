@echo off
setlocal

set "ROOT=%~dp0"
set "PLUGIN=%ROOT%BatteryDeck.sdPlugin"
set "TARGET=%APPDATA%\Elgato\StreamDeck\Plugins\com.teccu.batterydeck.sdPlugin"
set "DOTNET_EXE=dotnet"

rem win-x64向け発行のため、インストール済みなら64-bit版.NET SDKを優先する。
if exist "%ProgramFiles%\dotnet\dotnet.exe" set "DOTNET_EXE=%ProgramFiles%\dotnet\dotnet.exe"

rem マニフェストを検証してから発行し、設定ミスのまま配置するのを防ぐ。
echo [0/2] Checking plugin manifest...
powershell.exe -NoProfile -Command "try { Get-Content -LiteralPath '%PLUGIN%\manifest.json' -Raw -Encoding UTF8 | ConvertFrom-Json | Out-Null; exit 0 } catch { Write-Error $_; exit 1 }"
if errorlevel 1 (
  echo.
  echo ERROR: manifest.json is invalid. No files were installed.
  exit /b 1
)

rem Windows x64向けの単一ファイルとしてプラグインを発行する。
echo [1/2] Building BatteryDeck...
"%DOTNET_EXE%" publish "%ROOT%BatteryDeck.csproj" --configuration Release --runtime win-x64 --self-contained true -p:PublishSingleFile=true -o "%PLUGIN%\bin"
if errorlevel 1 (
  echo.
  echo ERROR: BatteryDeck build failed.
  exit /b 1
)

rem Stream Deckが実行中のファイルをロックしている場合は上書きを中止する。
if exist "%TARGET%\bin\BatteryDeck.exe" (
  powershell.exe -NoProfile -Command "try { $f = [System.IO.File]::Open('%TARGET%\bin\BatteryDeck.exe', 'Open', 'ReadWrite', 'None'); $f.Dispose(); exit 0 } catch { exit 1 }" >nul 2>&1
  if errorlevel 1 (
    echo.
    echo ERROR: BatteryDeck is currently in use by Stream Deck.
    echo Exit Stream Deck completely, then run this batch file again.
    exit /b 1
  )
)

echo [2/2] Installing plugin...
if not exist "%TARGET%" mkdir "%TARGET%"
xcopy "%PLUGIN%\*" "%TARGET%\" /E /I /Y >nul
if errorlevel 1 (
  echo.
  echo ERROR: Could not copy the plugin.
  echo Close Stream Deck and run this batch file again.
  exit /b 1
)

echo.
echo Build and installation completed.
echo Restart Stream Deck to load Battery Deck.
exit /b 0
