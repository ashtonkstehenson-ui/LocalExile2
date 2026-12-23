# Offline map readiness check

This diagnostic belongs to the combined verification branch. It requires the server changes for map preparation, the private map index and portal reservations. It loads the Gateway in a separate process, prepares the initial nodes of each requested Atlas and checks their server-side portal counters. It never starts the network host or reads a character save.

## Run on Windows

From the repository root, follow the [private staging instructions](../../../Agents/docs/poe2-1.0.md#include-endgame-encounters-in-the-private-stage) with both `--later-acts` and `--endgame`. Set `POE2_BUNDLES` to the matching local installation's Bundles2 directory. Install the normal decoder dependency under `Tools/ooz`. Use a fresh scratch directory with links to the private data and decoder. Keep all outputs private.

```powershell
$stage = (Resolve-Path 'artifacts/poe2-maps').Path
python -B scripts/re/poe2/install_data.py --verify $stage
if ($LASTEXITCODE) { throw 'Stage verification failed' }
dotnet build scripts/dev/MapReadiness -c Release
if ($LASTEXITCODE) { throw 'Diagnostic build failed' }
$probe = (Resolve-Path 'scripts/dev/MapReadiness/bin/Release/net10.0/MapReadiness.dll').Path
$scratch = Join-Path $env:TEMP ("map-check-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path "$scratch/Tools" | Out-Null
New-Item -ItemType Junction -Path "$scratch/data" -Target "$stage/data" | Out-Null
New-Item -ItemType Junction -Path "$scratch/Tools/ooz" -Target (Resolve-Path 'Tools/ooz').Path | Out-Null
$env:Game_POE2_BUILD = '1.0'
$env:Game_POE2_BUNDLES = $env:POE2_BUNDLES
$env:Game_POE2_SERVER_LEVELS = '1'
$env:Game_POE2_LATER_ACTS = '1'
$env:Game_POE2_ENDGAME = '1'
$env:Game_POE2_ENDGAME_OPEN = '0'
$env:Game_POE2_BOSSES = '1'
$env:Game_POE2_PROGRESSION_RULES = '1'
Push-Location -LiteralPath $scratch
try {
    dotnet $probe 1 2 1234567890
    if ($LASTEXITCODE) { throw "Map diagnostic exited with code $LASTEXITCODE" }
} finally { Pop-Location }
```

## Interpret the output

Each `NODE` line reports a preparation result. The `FIRST` count covers the initial requests. The tool retries refused nodes at most three times and exits with code 2 if any still fail. Fresh monster rolls can change the results. After each success it requests all six entries, checks that the instance and encounter stay fixed, then checks that an extra entry fails and the node remains incomplete.

The tool starts with synthetic Atlas state. It cannot establish that a campaign unlock, waystone debit, transfer, combat, persistent completion or live client works. Use the separate Core, Data and Gateway tests for the server-side parts of those checks.
