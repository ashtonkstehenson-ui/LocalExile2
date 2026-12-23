# PoE2 level generation

The Gateway uses `ServerLevelsPoe2` and `Poe2Level.Generate` with Steam `Bundles2`. The [1.0 setup guide](../poe2-1.0.md#generate-a-private-trial-dataset) covers the required local installation, .NET 10, Node.js and the locked decoder dependency. Run from the repository root. Set `LEVELGEN_POE2_BUNDLES` for a custom library.

```powershell
dotnet build scripts/re/levelgen/LevelGen.csproj -c Release
dotnet scripts/re/levelgen/bin/Release/net10.0/LevelGen.dll poe2 level 1 G1_town G1_2 G1_4
```

## A reproducible starting point

Steam build 27491293 with the 1.0 profile generated these three areas from seed 1 in the PoE2-only build.

| Area | Tile hash | Walkable cells | Placed objects |
|---|---:|---:|---:|
| G1_town | 892597717 | 21,190 | 81 |
| G1_2 | 13315637 | 520,562 | 30 |
| G1_4 | 326038131 | 911,636 | 51 |

Compare the same build, area and seed. A matching tile hash alone cannot establish that a quest object is reachable, that exits are paired correctly or that a player can return. Use the [Clearfell route](../poe2-1.0.md#run-the-clearfell-route) and [multi-seed task](https://ehco.github.io/LocalExile2/#WORLD-01) for those checks.

Use `scripts/re/levelgen/lg.ps1 poe2 files G1_town` to inspect the terrain files and identify missing or unparseable entries.
Use `scripts/re/levelgen/lg.ps1 poe2 graph G1_town` to inspect the topology, including room slots and edges.

## Seeds that stop the generator

Auth defaults to seed 1 unless `Game_SEED` is configured. With later acts enabled, `Poe2Areas.CampaignSeed` overrides two seed-1 layouts before the Gateway receives the ticket.
On Steam build 27491293 with the 1.0 profile, 8 of 240 random seeds failed for G1_4 and none of the same 240 failed for G1_2.
Six stopped with `Mismatching ground types` and two with `Failed to find suitable fill tile/room`. Three seeds from an earlier sample also stop with `Mismatching ground types`, each in a fresh process:

```powershell
dotnet scripts/re/levelgen/bin/Release/net10.0/LevelGen.dll poe2 level 1090313099 G1_4
dotnet scripts/re/levelgen/bin/Release/net10.0/LevelGen.dll poe2 level 1397430462 G1_4
dotnet scripts/re/levelgen/bin/Release/net10.0/LevelGen.dll poe2 level 252594745 G1_4
```

Without a capture the Gateway then serves the area with no collision, objects or exits. `Poe2LaterRescue` sends players back to town only from later acts. The cause is open. No client trace of these seeds exists, so it is unknown whether the client can build them.

## WORLD-08 later-area audit

Use the [verified private stage](../poe2-1.0.md#run-the-clearfell-route) and its matching installation. For a custom library, set `Game_POE2_BUNDLES` to the same `Bundles2` folder. Run from the repository root without spawn overrides.

```powershell
$env:Game_POE2_BUILD = '1.0'
$env:LE2_STAGE = (Resolve-Path 'artifacts/poe2-trial').Path
$env:LE2_LATER_SEEDS = '1,2'
$env:LE2_LATER_AREAS = $null
dotnet test tests/GameServer.Gateway.Tests -c Release --filter FullyQualifiedName~Audit_later_areas --logger 'console;verbosity=detailed'
```

The audit accepts one to eight distinct seeds and runs serially. Allow several minutes for the full run. Set `$env:LE2_LATER_AREAS = 'G4_12,G4_town'` for a smaller replay or unset `LE2_LATER_SEEDS` to skip the audit. A passing audit verifies each missing layout selected a town other than the failed area. Read the `AUDIT` lines for individual outcomes and `SUMMARY` for totals.

Steam build 27491293, profile 1.0, served 93 areas across G2 (20), G3 (20), G4 (25), G5 (19) and G6 (9). No P-prefixed interludes were served. The historical `P3_1` row was absent from WorldAreas. Both seeds reached the only gate in `G2_7`. At `G3_12` the terrain connected six of seven gates on seed 1 and one of seven on seed 2.

| Seed selection | Areas | Missing terrain | Unusable arrival | Walkable arrival | No external gate | At least one reachable gate |
|---|---:|---:|---:|---:|---:|---:|
| Raw 1 | 93 | 3 | 1 | 89 | 17 | 71 |
| Campaign 1 | 93 | 1 | 1 | 91 | 18 | 72 |
| Raw and campaign 2 | 93 | 5 | 1 | 87 | 17 | 69 |

Each walkable arrival has a free neighbouring cell. A reachable gate has a cardinal path from the default login to the Gateway trigger region. On both seeds `G5_1` had an unusable arrival, `G5_13` had a walkable arrival disconnected from its gate and eight areas reached only some gates. This terrain check excludes scripted travel, boats, town panels, stairs and live client behaviour.

- Both seeds failed to fill terrain in `G5_15`, selecting `G5_town` for rescue.
- Seed 2 also selected `G4_town` for `G4_12`, `G4_2_2` and `G4_3_2`, and `G6_town` for `G6_6_2`.
- Raw seed 1 failed at `G4_8b` and `G6_6_2`, selecting `G4_town` and `G6_town`. Campaign tickets use seeds 2 and 3 respectively. The former reached all three gates. The latter had a walkable arrival without an external gate.

[LaterActsPoe2Tests](../../../tests/GameServer.Gateway.Tests/LaterActsPoe2Tests.cs) reproduces the `G4_12` seed-dependent failure at the generator boundary. A simulated failure of the rescue town itself selects `G1_town` even when the town lists itself as a connection.

## Comparing local traces

- **PoE2 trace diff:** `lg.ps1 poe2 diff <area> <seed> [trace]` (`Poe2Diff.cs`, `Poe2Trace.cs`) runs the port on PoE2's
  files with `LevelRandom.Poe2Log` on. That log records the PoE2 kinds: `n`, `g` for Range with its lo, `i` for a direct
  Uniform (the shuffles), `r` for a direct raw draw, and `l` for one LcgBelow(n) per pick (840 for the orientation).
  The command compares the port's draws with the trace's and reports, in order:
  - the client draws made before the port's first, skipped (the world-map pre-pass);
  - the first divergence: index, kind, caller VA, argument and result, with the port's `Type.Method:line` and stage;
  - the rest as resynced difference blocks;
  - then the graph snapshots, the tiles, the tile hash, the doodads (order and set) and the walk grid.

  `u`/`g`/`i` compare as one family, and a kind-only difference is reported apart. `L` records are skipped, and `r`
  records too unless `--raw` is given. The `LEVELGEN_POE2_*` switches apply. Options: `--from N`, `--no-align`,
  `--around N`, `--blocks N`, `--all`. Tests: `Poe2TraceDiffTests` (made-up traces). G1_town seed 1 matches the
  client's 1205 draws, its tiles and its tile hash. The port draws one orientation `l(840)` that the client does not,
  and the client makes 646 more draws after the doodads.
- **What the PoE2 Gateway serves:** `lg.ps1 poe2 level [seed] [area…]` (all of Act 1 without areas) runs
  `Poe2Level.Generate` with no switches, as the Gateway does, and prints per area the time, size, doodads, objects,
  tile hash, each exit's room and entrance index, and the self-check against a capture. `lg.ps1 poe2 <area> <seed>`
  and `poe2 all` compare the objects through `Poe2Objects` too, and list the league lines left out; without a capture
  they still build the walk grid and the objects. `poe2 all` runs the four captured areas: G1_town, G1_2, G1_3 (the
  Mud Burrow, a `.dgr`, recorded 2026-11-29) and G1_4.

For implementation history of the shared terrain algorithms, consult the [archived generator notes](https://github.com/Ehco/LocalExile2/blob/965c2b49796275cbb06e1e192415cb5a9aea9ae3/Agents/docs/re/011-level-generation.md). The active generator reads PoE2 files only.
