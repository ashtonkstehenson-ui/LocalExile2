# Build and verify LocalExile2

## Offline checks

Use a clean checkout and the .NET 10 SDK. Run from the repository root in PowerShell. Package restore requires network access or a populated NuGet cache.

```powershell
$env:Game_POE2_BUILD = '1.0'
$env:LE2_STAGE = $null
$env:LE2_LATER_SEEDS = $null
$env:LE2_LATER_AREAS = $null
dotnet build GameServer.slnx -c Release
if ($LASTEXITCODE) { throw 'Build failed' }
foreach ($suite in 'Core', 'Data', 'Gateway') {
    dotnet test "tests/GameServer.$suite.Tests" -c Release --no-build
    if ($LASTEXITCODE) { throw "Failed suite $suite" }
}
```

The suites cover shared server code as well as PoE2-specific classes. No game files or empty data folders are required. With `LE2_STAGE` unset, Gateway reports three skips for two private route tests and the later-area audit. A [matching private stage](docs/poe2-1.0.md#generate-a-private-trial-dataset) enables the routes. The [later-area audit](docs/re/011-level-generation.md#world-08-later-area-audit) also requires `LE2_LATER_SEEDS`, so it remains the only skip in an ordinary staged run.

For data tools, walkmaps and contributor queue changes, run the following with Python 3.11 or newer. These tests use local synthetic inputs and simulated GitHub responses.

```powershell
python -B -m unittest discover -s scripts/re/poe2 -p "test_*.py"
python -B -m unittest discover -s scripts/walkmaps -p "test_*.py"
python -B scripts/dev/test_poe2_work.py
```

## Project map

| Path | Responsibility |
|---|---|
| `src/GameServer.Auth` | Local login, character selection, instance assignment and save operations |
| `src/GameServer.Gateway` | PoE2 connections, simulation, map generation and inventory writes |
| `src/GameServer.Core` | Account rules, protocol records, combat, inventory, progression and world state |
| `src/GameServer.Data` | PoE2 Steam bundle access, terrain and area generation |
| `src/GameServer.Storage` | SQLite saves shared by the two processes |
| `scripts/re/poe2` and `scripts/re/levelgen` | Private data generation and map checks |
| `Agents/roadmap` | Shared task data, contributor guide and interactive tracker |

The current server profile is PoE2 1.0. Leave `Game_CLIENT` unset or use `poe2`. Keep `Game_BIND` on loopback because local sessions use a shared development identity. The test suites and data generator do not require launching the game. Active data, private settings and outgoing builds belong outside Git.

[See what works](Status.md) · [Choose a task](Roadmap.md) · [Start an AI contributor](roadmap/START.md)
