# StellaSoraHeadless

A headless `.NET 10` combat simulator for Stella Sora. It loads and executes the game's live `Hotfix.dll` directly—without decompiling or recompiling game code—to run deterministic Auto Mode or replayed-input fights against the training dummy and emit standard `ss_jsonlog.txt` logs compatible with `Stella-Sora-Combat-Logger`'s Log Viewer.

## Quick Start

1. Run the CLI once (or create `config.json` at the repo root) and set `gameDir` to your Stella Sora install directory, the folder with `StellaSora.exe` in it (and optionally `logViewerExe` for `view_logs.bat`):

```json
{
  "gameDir": "C:\\Games\\Stella Sora",
  "logViewerExe": "C:\\Tools\\Log Viewer\\log_viewer.exe"
}
```

2. Launch the local web UI or run a simulation via the CLI:

```bat
:: Start the local web UI (Linux/macOS: ./ui.sh)
ui.bat

:: Quick team run
dotnet run --project src/Cli -c Release -- --team 127,125,107 --out "outputs\saved logs\demo.txt"
```

3. Inspect output logs in the [Log Viewer](https://github.com/MorphTheMoth/Stella-Sora-Combat-Logger/releases):

```bat
:: Linux/macOS: ./view_logs.sh
view_logs.bat
```
