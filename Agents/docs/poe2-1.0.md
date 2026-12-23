# PoE2 1.0 development

The default PoE2 profile on main is **1.0**.
The [0.5.5 release](https://github.com/Ehco/LocalExile2/releases/tag/v0.5.5) is archived for older installations.
Use separate data directories and disposable saves for each build. Keep the 0.5.5 checkout for regenerating its data.

## What this branch includes

- The corrected [0.5.5 release commit](https://github.com/Ehco/LocalExile2/commit/d89dac53bb497819fa11606cd73f6fd51a1a772b), including the inventory and stash fixes and [@fdarkam's early port](https://github.com/Ehco/LocalExile2/pull/1).
- [@sealils](https://github.com/sealils/LocalExile2/tree/49d4914c4825b6070fb9654db6052d138ce8591e) contributed PR #5 and the following 224 commits covering simulation, bosses, combat, areas and progression. The merge retains that history.
- [@overabstractor](https://github.com/overabstractor/LocalExile2/tree/c70a7e49c576598fd641d34f2182122f5e1f7e7f) contributed the 1.0 message mappings, layouts, stat changes, terrain variant and data tools used here. Their fork covers Steam builds 27347227 and 27353744. This branch leaves out viewer integration, automatic pickup, automatic ground cleanup and the client preparation package.

Both servers run PoE2 only. Leave `Game_CLIENT` unset or set it to `poe2`.
Keep `Game_BIND` on loopback. Local sessions share a development identity.
An unset `Game_POE2_BUILD`, `1.0` and `1.0.0` select 1.0. Use `0.5.5` only for legacy tests.
Leave `Game_POE2_ID_SHIFTS` unset to use the built-in mapping. Both servers print the selected profile at startup.
If using a custom `Game_GATEWAY_PORT`, set it in both environments so the login assignment matches the listener.

## Renly and moving attacks

This release adapts [osmnbtrclk’s PR #8](https://github.com/Ehco/LocalExile2/pull/8) to the Echo build.

- After the Miller quest, choose Renly's reward and place it in an empty backpack cell. The 1.0 client
  uses the same message for reward picks and vendor purchases. The server assigns fresh item IDs across
  windows so a delayed reward click cannot spend gold at the next shop.
- Hold a direction and fire a bow or use Lightning Arrow. The server continues walking during a ranged
  basic attack or a skill marked `UsableWhileMoving`. Turning or stopping preserves the pending shot.
  Explicit movement restrictions take priority. The server still estimates full walk speed between
  position reports, so individual attack slowdowns can cause differences.
- The optional movement helper recognizes the older four-site layouts and the six-site layout on
  Steam build 27491293. The two additional changes address action snapback and the weapon stance after
  area travel. The server never runs this helper automatically. Its `--check` mode is read-only.
  A partial upgrade creates a separate `.before-position-upgrade` backup and preserves the first backup.

The contributor reported the live Ranger and reward results. Integration checks used simulated sessions
for the reward, shop, held shots, collision and steering, plus a read-only client layout check.
Run `python -B scripts/re/poe2/test_patch_position.py` to check the helper against synthetic fixtures.

The client exe that ships to an install must carry those patches: run
`python -B scripts/re/poe2/patch_position.py data/poe2/PathOfExileSteam.patched.exe` (six sites: position, echo,
action-lockstep, action-distance, action-never, stance) before copying it into the Steam install as
`PathOfExileSteam_le2.exe`. An unpatched copy rubber-bands on walks and rolls in a straight line.

## Reproduce the offline tests

Use the [offline checks](../GettingStarted.md#offline-checks) from a clean checkout. The contributor queue and proof for individual checks are in the [feature tracker](https://ehco.github.io/LocalExile2/).

The Release build passed with no warnings. Core passed 2,104 tests, Data passed 138, and Gateway passed 49 offline. Enabling the private stage for Steam build 27491293 brought Gateway to 50 passed with no skips. The generator, walkmap and roadmap tools passed 71 Python tests. The archived 0.5.5 PoE2 profile passed the same offline suites. Rerun the checks for each change.

[LocalSessionPoe2Tests](../../tests/GameServer.Core.Tests/LocalSessionPoe2Tests.cs) exercises both directions of the
login codec, character listing, Play, area entry, movement, inventory changes and rejoining. It uses synthetic
messages, an in-memory account store and a deterministic area assignment.
[CombatRoutePoe2Tests](../../tests/GameServer.Core.Tests/CombatRoutePoe2Tests.cs) checks that a kill only gives
one reward, a scroll stays on the ground until picked up, and a stash deposit survives rejoining.
[AttackEffectsPoe2Tests](../../tests/GameServer.Core.Tests/AttackEffectsPoe2Tests.cs) compares mana leech with
0%, 80% and 100% physical damage conversion. It also checks that supports can prevent guaranteed bleeding and ignite.
[JewelSocketsPoe2Tests](../../tests/GameServer.Core.Tests/JewelSocketsPoe2Tests.cs) exercises jewel insertion and
removal on a Primordial Blade in the main hand and backpack. It also checks rejected clicks and reloads a rolled jewel.
[ReflectionPoe2Tests](../../tests/GameServer.Core.Tests/ReflectionPoe2Tests.cs) checks the innate skill, its supports,
the double's attacks and their contact times, Cyclone release, weapon changes and the two animation requests using synthetic data.

The Bejewelled base implicit selects jewel sockets. A new Primordial Blade has two. To exercise the server path,
pick up a jewel, place it in an empty socket, and remove it with the cursor empty. On build 27491293, the socket
panel sends **put** as code `0x39` (wire `0x3e`, 18 bytes) and **take** as code `0x38` (wire `0x3d`, 19 bytes).
`InstanceGemsPoe2.ReadSocketClick` reverses the legacy socket directions for 1.0. Grid pickup and placement
remain code `0x2a` and `0x2c` (1.0 wire `0x2f` and `0x31`).

After the route byte, both socket requests carry the inventory ID, item ID and zero-based socket index.
The third byte from the end (`m[^3]`) selects the host's own sockets (`0xff`) or an inherent skill's support
sockets (`0` for Echo's Reflection). A successful change replaces the host with a
fresh item ID, updates the cursor and refreshes equipped stats. A refused click leaves both items in place.
`SavedCraft.Sockets` still holds type hashes with zero for an empty socket. `SavedCraft.Jewels` stores full jewel
records by socket index, preserving mods, item level, corruption and names across reloads.

For a rune or soul core, use the normal item-on-item request (`0x8f`). The crafting rules check `crafting.json`
first. When that table lacks the core, the server can use the effects and jewellery flag from `item-types.json`
to fill a compatible empty augment socket. Only the full crafting table records whether a core fits unique items,
so the fallback excludes uniques. Both paths reject Bejewelled bases.

A loopback check ran Auth and Gateway as separate processes with a disposable SQLite database and a local password
account. It verified login, character selection, movement and all 134 inventory grids. The harness moved seven scrolls
from (0,0) to (3,2) and verified the position by reconnecting. Camp and Clearfell both passed using simulated input.

## Generate a private trial dataset

The staged generator in this branch targets **1.0**. It needs a locally installed Steam copy, Python 3,
Node.js with npm and .NET 10. For a non-default Steam library, pass `--bundles` with the path to its `Bundles2` directory.
Run the following from the repository root.

```powershell
$env:Game_POE2_BUILD = '1.0'
dotnet build scripts/re/poe2/steamdump/SteamDump.csproj -c Release
dotnet build scripts/re/levelgen/LevelGen.csproj -c Release
npm ci --prefix Tools/ooz --ignore-scripts --no-audit --no-fund
python -B scripts/re/poe2/install_data.py --check
python -B scripts/re/poe2/install_data.py --stage artifacts/poe2-trial
```

The generator defaults to a fresh directory under `artifacts/`. It writes a manifest with the Steam build and filenames,
logs for each stage, and a private `data/` tree. Use `--stage` for a specific new directory. An existing destination
is rejected. Nothing is installed over active data. Only use output from a completed run with `partial` set to
`false`. Keep the generated files out of Git. During staging the generator ignores `QUEST_OBJECTS_OUT`,
so a standalone output override cannot overwrite an existing quest catalogue.

On Steam build **27491293**, all 23 steps produced 27 JSON files. Build detection worked with `Game_POE2_BUILD` unset. The staged Clearfell round trip passed,
and the seed-1 tile hashes for G1_town, G1_2 and G1_4 matched the values in the [level generation notes](re/011-level-generation.md).
With `--later-acts --client-tables`, the generator produced 203 files in 26 steps. Regenerate older stages
in a new folder for the Riverbank checks. They require quest definitions and the updated weapon stances.

On Steam build **27353744**, the first 17 steps completed and produced 21 JSON files, including 52 server-object types.
All 134 inventory definitions matched the installed table. The plain topology variant changes from 57 to 58.
Selecting the older variant on the new build prevented Clearfell Encampment from generating.

### Include endgame encounters in the private stage

Add `--endgame` to a full generation to include the optional map monster tables.
It works independently of `--later-acts`. For a fresh combined stage, run

```powershell
python -B scripts/re/poe2/install_data.py --stage artifacts/poe2-maps --later-acts --endgame
python -B scripts/re/poe2/install_data.py --verify artifacts/poe2-maps
```

The generator follows both the map's pack references and the pack's area references.
It writes `monster-varieties-endgame.json` and `monster-packs-endgame.json` under
the stage's `data/poe2`. The Gateway reads them from its corresponding private
data directory with `Game_POE2_ENDGAME=1`. Existing campaign rows take priority.
The additional tables do not grant hub access. A pack reference alone cannot
establish that a layout is reachable or that its objective can be completed.

### Generate the Echo catalogue

The private stage includes `mods.json` and `item-types.json`. The optional unique catalogue is a separate
step. For an Echo-only trial on build **27491293**, run the following after staging. Use the same local
`POE2_BUNDLES` path as the stage if Steam is installed elsewhere.

```powershell
$stage = (Resolve-Path 'artifacts/poe2-trial').Path
$env:POE2_CACHE = Join-Path $stage 'cache'
python -B scripts/re/poe2/uniques.py --echo-only "$stage/data/poe2/uniques.json"
if ($LASTEXITCODE) { throw 'Echo catalogue generation failed' }
```

This reads the staged `item-types.json` beside the destination and the local game tables. It creates a new
file with one unique and refuses to overwrite an existing file. It uses the eleven `IterExsilium` rolls,
matches the full import's equivalent mod IDs for save compatibility and omits website-only descriptive text.
Both import paths retain Bejewelled and resolve `UniqueGrantsReflection1` through `ModGrantedSkills` to
the Reflection gem. On this build the two implicit hashes are 28411 and 61743. The grant also has a
lookup-only row in `mods.json` and cannot roll as a random affix.

For the **full catalogue** instead, set `$env:POE2_UNIQUES_OUT` to a separate unused output path and run
`python -B scripts/re/poe2/uniques.py`. This path fetches the poe2db index and one page per unique.
Add `--offline` if those pages are already cached in `Tools/re/out/poe2db`. Clear the temporary
`POE2_UNIQUES_OUT` and `POE2_CACHE` settings after generation.

The Gateway reads `data/poe2/uniques.json` in its working directory. For a new test setup, copy the chosen
catalogue there alongside the matching staged data before starting the server. Keep a populated catalogue
intact when trying the one-item version in a separate setup. Run `python -B scripts/re/poe2/test_echo_catalog.py`
to check the lookup and overwrite guards with synthetic tables.

## Compare quest and skill data with the client

Run the normal private stage with `--later-acts --client-tables` for a full data comparison.
The first option adds monster varieties, packs and NPCs with their dialogue variants.
NPC definitions come from the NPC and dialogue tables, including variants absent from
a single generated map. This catalogue does not certify that every layout generates.
The second option adds `data/poe2/client-tables.json` and table files under
`data/poe2/client-tables/`. The manifest records undecoded names separately.
Keep these files private and install only a validated stage that matches the client.

The Gateway loads quest definitions and their ordered stages from `quests.json`.
A session's QuestStage checks required and excluded flags without awarding progress.
The client draws its tracker from the flags. SkillGems, GemEffects and GrantedEffects
keep their original row numbers. The skill engine can resolve weapon grants by the
linked ActiveSkills id when no effect-specific handler exists. Additional rows are
available through Poe2ClientTables. A data row alone does not implement an encounter,
NPC action or skill mechanic.

Use `Game_POE2_LATER_ACTS=1` on both processes. Enable `Game_POE2_QUEST_OBJECTS=1`,
`Game_POE2_QUEST_TRAVEL=1`, `Game_POE2_BOSSES=1`, `Game_POE2_GEMS=1` and
`Game_POE2_REWARD_WINDOW=1` on the Gateway. The optional `Game_POE2_LATER_OBJECTS=all`
includes NPC component layouts without live verification. Leave proximity kill credit
off. With the local default seed, G4_8b uses 2 and G6_6_2 uses 3 to avoid overlap
failures. G5_15 still fails terrain fill on the tested client data.

## Mouse movement

Generate item-types.json and player-clips.json from the same build. Use the
ItemClasses.ItemStance foreign key for weapons and shields. A Wooden Club uses
OneHandSword (row 3). The active mace record in 0x324 needs the stance name and
refresh byte on login and equipment changes. The default stance lacks DoubleSlam.
RealWorldPoe2Tests checks the Warrior's record, Rolling Slam contacts and every
Melee animation variant. Ordinary attack combo order is still estimated.

Rolling Slam checks the player's walkable cells through the last contact and sends one
stationary direction at recovery. A new movement command supersedes the pending stop.
For a live check, aim into a wall, release, then click along the wall during recovery.
The carry distance remains an estimate. See AreaAttackPoe2Tests for the offline cases.

In click-to-move mode, select Move on the skill bar and bind it to the left mouse button.
The server lists the built-in Move action on entry, stores the binding across areas and
rejoins, and walks toward the clicked cell after release. A new click redirects the route.
Long clicks refresh their direction after eight cells. Short clicks aim at the target
cell. Switching to direction input keeps the position reached during the click.
The existing direction controls remain available. The packed slot value uses 0xff2909
for Move so its wire id 0x20002909 fits the existing 24-bit skill field.

## Start at the Riverbank

Use the generated 1.0 data, a matching Bundles2 directory and the Node decoder. Set
`Game_POE2_CAMPAIGN_START=1` and `Game_POE2_BOSSES=1` for both servers before launching.
Leave `Game_POE2_START_AREA`, `Game_POE2_SPAWN` and `Game_POE2_ARRIVE` unset. Explicit test overrides take precedence.

Fresh characters start in G1_1 at the introduction room's first walkable default point.
Campaign login restores saved gems only, including after travel or removing the last gem.
Movement, dodge and the equipped weapon's attacks remain available. After MillerDefeated,
Renly offers one level 1 SkillGemUncutQuest1. Cutting it grants the chosen skill.
Characters.StartSkillGem and the uncut test grant apply only outside campaign mode.
Existing saved gems have no provenance and are preserved.

Upgrading a socketed skill requires a row for the exact base level of the uncut gem.
If that row is missing, both gems and the linked supports stay in place. Equipment
bonuses affect the active skill while the saved gem keeps its base level.
The campaign exit and town portal require MillerDefeated with bosses enabled. Rejoining
before the kill returns to the Riverbank. Characters with camp progress retain camp entry.
Riverbank entry grants SamuelDyingWords for TheMiller stage 6 until the opening cinematic
is implemented. For the wounded man, stage with `--later-acts`, set `Game_POE2_LATER_ACTS=1`
on both servers and enable `Game_POE2_QUEST_OBJECTS=1` and `Game_POE2_LATER_OBJECTS=all`
on Gateway. The default filter excludes his unverified layout on build 27491293.
He uses the spare default2 marker in the intro room. His interaction sets SamuelZombieAttackSeen.
The exact cinematic placement and synchronized stabbing animation remain unverified.
Without campaign mode the standard development login still enters camp directly.

On build 27491293, separate Auth and Gateway processes handled two logins each for a fresh
campaign character and a character with the Miller reward already claimed. The first retained
the introduction at the Riverbank. The second returned to camp with the reward flag intact.
Both retained the moved inventory stack. These checks used disposable saves and simulated input.

### Riverbank to Clearfell Encampment

A gate transfer from G1_1 to G1_town uses the town room's walkable entrance1.
The lumbermill transition is the exit object and can sit outside the walkable grid.
A capture without this marker uses the waypoint arrival or the usual camp spawn.
RealWorldPoe2Tests walks from the post-Miller landing to RenlyIntro and checks
that no return transfer fires. Waypoint and portal travel retain their own rules.

## Run the Clearfell route

The [real-map test](../../tests/GameServer.Gateway.Tests/RealWorldPoe2Tests.cs) uses the staged tables and the
installed bundles. The commands assume the stage path above. If that path already exists, generate to a new one
or check the existing stage against the installation first:

```powershell
python -B scripts/re/poe2/install_data.py --verify artifacts/poe2-trial
```

It stops on an unfinished or partial stage, missing files, another profile, or a Steam build other than the installed one.
If Steam's `appmanifest_2694490.acf` is not in the library, or describes another folder, it says that the builds were not
compared. The test applies the same rules before it plays a session. Keep optional gameplay switches at their defaults.

```powershell
$env:Game_POE2_BUILD = '1.0'
$env:LE2_STAGE = (Resolve-Path 'artifacts/poe2-trial').Path
dotnet test tests/GameServer.Gateway.Tests -c Release --logger 'console;verbosity=detailed'
```

For a non-default Steam library, set `Game_POE2_BUNDLES` to the same `Bundles2` path used during staging.
With the stage enabled, all 33 PoE2 Gateway tests passed on build 27353744. On seed 1, the test spoke to Renly,
walked to Clearfell, defeated a level-two monster in five attacks, collected four gold manually and returned
to camp with 18 XP. The simulated character finished the fight with 86 of 100 life. The default monster filter
skipped the Rotten Wolf variant with a Preload component. This run produced 99 monsters from 133 pack members.

A second route in the same file goes from camp through Clearfell to the Grelwood (G1_4) and back, with wild areas from seeds
1, 2 and 1234567890. It checks the exits against the level graph, the way to every NPC and waypoint except wall notices, the talk with Una at
the Tree of Souls, and the layout, items, gold and experience on the way back after another seed was generated. Only one
Clearfell monster is placed. A failure names the area and seed. [Some other seeds](re/011-level-generation.md#seeds-that-stop-the-generator) cannot be generated yet.

These are server checks. Separate live checks on Steam build 27491293 covered login, the character list,
Clearfell Encampment, movement and sword combat.
The full route and quest progression still need live verification.

## Waystone recovery

With the optional endgame enabled, `/atlas run <node>` prepares the layout and monsters before spending the waystone.
If generation fails or the entrance cannot reach every required target, the player stays in the hub with the waystone
and any earlier portals intact. Retry the command for a fresh seed. A successful run reuses the checked layout and
monsters on re-entry. The [server tests](../../tests/GameServer.Core.Tests/EndgamePoe2Tests.cs) use synthetic encounters
and check four-direction walk-grid connectivity. Live map traversal still needs verification.

If a map boss marker is blocked, preparation can place that boss one cell north, south, east or west on open
ground. The entrance must still reach the resulting position. A valid marker stays in place. This adjustment
leaves campaign placements and the underlying terrain unchanged.

After preparation, the Gateway waits for Auth to confirm the inventory write before publishing the new map.
A rejected save leaves the previous run intact. If the reply was lost, reconnect to check the stored inventory.
The Gateway cannot tell whether Auth committed the debit in that case and does not retry it. Open maps live
in memory, so the debit and map creation cannot survive every process failure as a single transaction.

The [Core portal tests](../../tests/GameServer.Core.Tests/EndgamePoe2Tests.cs) cover six entries per waystone
and reject late completion after the same map opens again. Clicking the hub's return portal and using
`/atlas enter` draw from the same six entries. A return click must match the current cast, run, area and instance.
Replacing the portal during the walk leaves the new portal and the entry count intact.
The [Gateway tests](../../tests/GameServer.Gateway.Tests/EndgamePoe2Tests.cs)
hold the first assignment open to check that a second portal waits for the same instance. These checks use
simulated sessions. Live portal travel still needs verification.

[Poe2EndgameDataTests](../../tests/GameServer.Data.Tests/Poe2EndgameDataTests.cs) checks sparse Atlas tables in memory.
An empty weight list gives each biome weight 100. A short list gives omitted entries weight zero.
If a biome has no candidates, the Atlas draws from maps with a positive weight elsewhere. If none qualify, only
the hub remains. Missing or invalid tier levels fall back to 64 plus the tier unless a valid row exists.

[EndgamePoe2Tests](../../tests/GameServer.Core.Tests/EndgamePoe2Tests.cs) uses synthetic monsters and instance memory
to check a town portal out of a map and an Atlas portal back into it. The last target grants completion once across
overlapping visits. A named boss takes priority over other rare targets. The Gateway uses this instance memory
when `Game_POE2_PROGRESSION_RULES=1`. Each kill is credited by its index in the original encounter, even when
a returning session only sees the surviving monsters. A replacement run starts with its own targets.

The [map readiness diagnostic](../../scripts/dev/MapReadiness/README.md) checks preparation, six portal
reservations per accepted map and refusal of a seventh entry using an isolated private stage.

Generated hub exits and the World panel pin require endgame travel to be enabled for the session
and use the same access check as `/atlas hub`. A saved waypoint alone cannot unlock the hub.
`EndgamePoe2Tests` covers loaded quest flags, stale waypoints and the development override.
It also closes and reopens a temporary SQLite database after a synthetic dialogue. Fresh sessions
can use both routes only if the dialogue finished and its quest flag was saved.
QUEST-10 remains open. Verify the earned flag before the first hub entry with the override off, since
entering the hub can itself add flags that allow return visits. Then check access after reconnecting.

If a new map replaces a pending transfer, the Gateway releases the discarded destination with its own ticket.
The test uses the Auth instance registry to verify that the abandoned instance is empty and can expire.

## Before a playable release

1. Complete the live Clearfell route on the target build, including camp exits in both directions and reconnect.
   Test a full backpack and a held stack across reconnects.
2. Verify message boundaries marked as estimates in `Poe2WireIds`. The 1.0 profile suppresses the old variable
   message for scripted events and links between quest objects. The Fallen Hooded One sequence needs a live check.
   The buff implementation list is empty upstream, so implementation-specific counts still need confirmation.
3. Check world generation with repeated seeds, NPC placement, objectives and save recovery in a second area.
   Compare with the older regression fixtures when they are available. Keep old saves backed up.
4. Publish a compatibility claim only for builds with recorded live results. Preserve the 0.5.5 release separately.

## Optional Windows Waypoint profile

This section applies to deployments that already have the external Waypoint launcher
and a server batch file. A source checkout includes only the adapter. The build and
server tests above run independently of this launcher.

The Windows deployment uses Waypoint/Waypoint.exe with a sibling poe2.profile marker.
Its server root is the parent of that folder. Build Waypoint/Waypoint.slnx in Release
and publish Waypoint/src/Waypoint for win-x64. Keep scripts/dev/live.ps1 and the existing
启动服务端.bat at the server root in their respective paths. The adapter reads literal
Game_ settings from the batch file, fixes loopback ports 21265 and 6112 and starts only
Auth and Gateway. Stop after disconnecting. It signals only processes from this root.
Use the original console controls if you started with the batch file.

Run Waypoint.exe --check to exercise the profile and temporary settings round trip.
Use scripts/dev/live.ps1 -Action Check for server prerequisites without launching anything.
