"""Generate PoE2 1.0 server-side JSON into a fresh local stage. Never install it over live data.

From the repository root, build the two tools in Release and run npm ci in Tools/ooz first.
    python scripts/re/poe2/install_data.py --check
    python scripts/re/poe2/install_data.py --stage artifacts/trial --through experience_levels --keep
    python scripts/re/poe2/install_data.py --stage artifacts/full
    python scripts/re/poe2/install_data.py --verify artifacts/full

Use --bundles or POE2_BUNDLES for a different Steam library. POE2_STEAMDUMP and
POE2_LEVELGEN override the built executables. Review the stage's manifest and logs
before using any output. Extracted files are local to this installation.
"""
import argparse
import contextlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import sys
import tempfile
import time
import traceback

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
OOZ = REPO / "Tools/ooz"
SCHEMA = REPO / "data/schema/schema.min.json"
BOSSES = REPO / "src/GameServer.Core/Protocol/Instance/Bosses"
# Dependencies run first. server_objects uses the same private cache and extractor.
STEPS = ["experience_levels", "passives", "mods", "buffs", "quests", "chests", "stash_layouts", "item_types", "gems",
         "bosses", "monster_varieties", "monster_hit_types", "monster_mods", "monster_skills", "animation_clips",
         "player_clips", "server_objects", "supports", "ground_effects", "monster_emerge", "quest_objects",
         "passive_tree", "crafting"]
LATER_STEPS = {
    "monster_varieties_later": ("monster_varieties", {"POE2_LATER_ACTS": "1"}),
    "server_objects_later": ("server_objects", {"POE2_EXTRA_OBJECTS": "campaign-npcs"}),
}
OPTIONAL_STEPS = {**LATER_STEPS, "monster_varieties_endgame": ("monster_varieties", {"POE2_ENDGAME": "1"})}
EXTRA_OUTPUTS = {"monster_varieties_later": ["monster-packs-later"],
                 "monster_varieties_endgame": ["monster-packs-endgame"],
                 "passives": ["gold-respec-prices"], "mods": ["words"],
                 "monster_varieties": ["default-monster-stats", "monster-packs"]}


def tool(name, project):
    exe = name + (".exe" if os.name == "nt" else "")
    return Path(os.getenv("POE2_" + name.upper()) or project / "bin/Release/net10.0" / exe).resolve()


def preflight(args, steps, steamdump, levelgen):
    errors = []
    if args.stage and os.path.lexists(args.stage):
        errors.append(f"Stage already exists: {args.stage}. Choose a new directory.")
    destination = (args.stage or REPO / "artifacts").resolve()
    if args.bundles.parent in (destination, *destination.parents):
        errors.append("Choose a stage outside the game installation.")
    if not (args.bundles / "_.index.bin").is_file():
        errors.append(f"No _.index.bin in {args.bundles}. Set --bundles to the Steam Bundles2 directory.")
    if not steamdump.is_file():
        errors.append(f"Missing {steamdump}. Run dotnet build scripts/re/poe2/steamdump/SteamDump.csproj -c Release")
    if "server_objects" in steps and not levelgen.is_file():
        errors.append(f"Missing {levelgen}. Run dotnet build scripts/re/levelgen/LevelGen.csproj -c Release")
    if not shutil.which("node"):
        errors.append("Node.js is required on PATH.")
    # SteamDump looks for Tools/ooz by walking upwards from its binary.
    if not (OOZ / "node_modules/ooz-wasm/package.json").is_file():
        errors.append("Missing ooz-wasm. Run npm ci in Tools/ooz.")
    if not any((p / "Tools/ooz/ooz_worker.mjs").is_file() for p in steamdump.parents):
        errors.append("Build SteamDump inside the checkout containing Tools/ooz/ooz_worker.mjs.")
    inputs = [HERE / (name + ".py") for name in STEPS + ["dat", "extractor", "geometry_attacks", "spawned_objects"]]
    if "client_tables" in steps:
        inputs.append(HERE / "client_tables.py")
    inputs.extend([HERE.parent / "ot_components.py", HERE / "buff-lists.json"])
    if (HERE / "poe2db-mods.json").is_file():
        inputs.append(HERE / "poe2db-mods.json")
    if "monster_varieties" in steps:
        inputs.extend(list(BOSSES.glob("*.cs")) or [HERE / "boss-script-monsters.json"])
    for path in [*inputs, SCHEMA, OOZ / "ooz_worker.mjs"]:
        if not path.is_file():
            errors.append(f"Missing {path}")
    if errors:
        raise SystemExit("\n".join(errors))
    return inputs


def steam_build(bundles):
    manifest = bundles.parent.parent.parent / "appmanifest_2694490.acf"
    if manifest.is_file():
        text = manifest.read_text(encoding="utf-8", errors="replace")
        folder = re.search(r'"installdir"\s+"([^"]+)"', text)
        match = re.search(r'"buildid"\s+"(\d+)"', text)
        # A copy kept beside the Steam installation is not the build Steam lists.
        if match and (not folder or folder[1].casefold() == bundles.parent.name.casefold()):
            return match[1]
    return "unknown"


def verify_stage(stage, build):
    """Check a finished stage against the installed Steam build. Returns what could be compared, exits on a mismatch.

    The Gateway tests' LocalStage applies the same rules before a private route.
    """
    again = "Generate a new stage from the selected installation."
    try:
        manifest = json.loads((stage / "manifest.json").read_text(encoding="utf-8"))
    except FileNotFoundError:
        raise SystemExit(f"No manifest.json in {stage}. It is written last, so the run did not finish. {again}") from None
    except ValueError as exc:
        raise SystemExit(f"Unreadable manifest.json in {stage}: {exc}. {again}") from None
    if not isinstance(manifest, dict) or not all(isinstance(manifest.get(k), list) for k in ("steps", "files")):
        raise SystemExit(f"The manifest.json in {stage} lists no steps or files. {again}")
    if manifest.get("profile") != "1.0":
        raise SystemExit(f"The stage's profile is {manifest.get('profile')}, not 1.0. {again}")
    if manifest.get("partial") is not False:
        raise SystemExit(f"The stage is partial ({len(manifest['steps'])} steps). Run the generator without --through.")
    missing = [name for name in manifest["files"] if not (stage / "data" / name).is_file()]
    if missing or not manifest["files"]:
        raise SystemExit(f"The stage misses {len(missing)} of its {len(manifest['files'])} files: {', '.join(missing[:3])}. {again}")
    staged = manifest.get("steamBuild")
    if not isinstance(staged, str) or not staged.isdigit():
        return f"The stage does not name its Steam build. Installed: {build}. Not compared."
    if build == "unknown":
        return f"The stage is from Steam build {staged}. The installation's build is not available. Not compared."
    if staged != build:
        raise SystemExit(f"The stage is from Steam build {staged}, the installation is build {build}. {again}")
    return f"The stage and the installation are both Steam build {build}."


def validate(data, name, build):
    outputs = ["poe2/" + stem + ".json" for stem in [name.replace("_", "-"), *EXTRA_OUTPUTS.get(name, [])]]
    if name == "experience_levels":
        outputs = ["tables/ExperienceLevels.json"]
    for relative in outputs:
        path = data / relative
        with path.open(encoding="utf-8") as source:
            rows = json.load(source)
        if not isinstance(rows, (dict, list)) or not rows:
            raise ValueError(f"Empty or invalid output: {relative}")
        if name in ("animation_clips", "player_clips"):
            # The standalone scripts stamp an old, fixed Steam build.
            rows["build"] = build
            with path.open("w", encoding="utf-8") as output:
                json.dump(rows, output, separators=(",", ":"))
    if name == "client_tables":
        for table, expected in rows["rows"].items():
            if not table.isalnum():
                raise ValueError("Invalid table name")
            relative = f"poe2/client-tables/{table}.json"
            with (data / relative).open(encoding="utf-8") as source:
                records = json.load(source)
            if len(records) != expected or any(r["_row"] != i for i, r in enumerate(records)):
                raise ValueError(f"Incomplete client table: {table}")
            outputs.append(relative)
    return outputs


def generate(root, stage, steps, build):
    # The standalone scripts derive their output directories from __file__. Only
    # the selected source inputs exist here, with no previous JSON or area captures.
    scripts = root / "scripts/re/poe2"
    sys.path.insert(0, str(scripts))
    sys.argv = sys.argv[:1]
    import dat
    dat.SCHEMA = str(SCHEMA)
    outputs = []
    try:
        for done, name in enumerate(steps, 1):
            start = time.monotonic()
            log_path = stage / "logs" / (name + ".log")
            with log_path.open("w", encoding="utf-8") as log:
                try:
                    with contextlib.redirect_stdout(log), contextlib.redirect_stderr(log):
                        try:
                            script, settings = OPTIONAL_STEPS.get(name, (name, {}))
                            os.environ.update(settings)
                            try:
                                runpy.run_path(str(scripts / (script + ".py")), run_name="__main__")
                            finally:
                                for key in settings:
                                    del os.environ[key]
                        except SystemExit as exc:
                            if exc.code not in (0, None):
                                raise
                        outputs.extend(validate(root / "data", name, build))
                except (Exception, SystemExit) as exc:
                    traceback.print_exc(file=log)
                    raise SystemExit(f"{name} failed: {exc}. See {log_path}") from exc
            print(f"{done}/{len(steps)} {name} {time.monotonic() - start:.0f}s", flush=True)
    finally:
        dat.extractor.close()
    return outputs


def main():
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(HERE))  # Embedded Python may omit the script directory.
    from extractor import DEFAULT_BUNDLES
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--check", action="store_true", help="Check paths and prerequisites without writing or extracting")
    parser.add_argument("--verify", type=Path, metavar="STAGE", help="Compare an existing stage with the installation, writing nothing")
    parser.add_argument("--bundles", type=Path, default=DEFAULT_BUNDLES)
    parser.add_argument("--stage", type=Path, help="New directory, default artifacts/poe2-<random>")
    parser.add_argument("--through", choices=STEPS, default=STEPS[-1], help="Stop after this step for a partial trial")
    parser.add_argument("--keep", action="store_true", help="Keep extracted files in the stage's cache directory")
    parser.add_argument("--later-acts", action="store_true", help="Include campaign monsters, packs and NPCs beyond Act 1")
    parser.add_argument("--endgame", action="store_true", help="Index endgame map pack references in a separate pair of files")
    parser.add_argument("--client-tables", action="store_true", help="Preserve all decoded quest and skill rows")
    args = parser.parse_args()
    args.bundles = args.bundles.resolve()
    if args.verify:
        if args.stage or args.check:
            parser.error("--verify takes no --stage or --check")
        if not (args.bundles / "_.index.bin").is_file():
            raise SystemExit(f"No _.index.bin in {args.bundles}. Set --bundles to the Steam Bundles2 directory.")
        print(verify_stage(args.verify.resolve(), steam_build(args.bundles)))
        return
    steps = STEPS[:STEPS.index(args.through) + 1]
    if args.later_acts:
        if steps != STEPS:
            parser.error("--later-acts requires the full base stage")
        steps.extend(LATER_STEPS)
    if args.endgame:
        if args.through != STEPS[-1]:
            parser.error("--endgame requires the full base stage")
        steps.append("monster_varieties_endgame")
    if args.client_tables:
        steps.append("client_tables")
    steamdump = tool("SteamDump", HERE / "steamdump")
    levelgen = tool("LevelGen", HERE.parent / "levelgen")
    inputs = preflight(args, steps, steamdump, levelgen)
    build = steam_build(args.bundles)
    profile = os.getenv("Game_POE2_BUILD") or ("1.0" if build in ("27347227", "27353744", "27491293") else None)
    if profile and profile.strip() in {"1.0", "1.0.0"}:
        profile = "1.0"
    if profile != "1.0":
        raise SystemExit("This staging tool uses the 1.0 schema. Set Game_POE2_BUILD=1.0 for a verified 1.0 installation.")
    print(f"Steam build {build}, {args.bundles}, {len(steps)} steps", flush=True)
    if args.check:
        return
    if args.stage:
        stage = args.stage.resolve()
        stage.mkdir(parents=True, exist_ok=False)
    else:
        (REPO / "artifacts").mkdir(exist_ok=True)
        stage = Path(tempfile.mkdtemp(dir=REPO / "artifacts", prefix="poe2-"))
    print(f"Stage: {stage}", flush=True)
    (stage / "logs").mkdir()
    with tempfile.TemporaryDirectory(dir=stage, prefix=".work-") as temp:
        root = Path(temp)
        for source in inputs:
            dest = root / source.relative_to(REPO)
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, dest)
        # Ignore output redirects and debug flags inherited from standalone tools.
        for key in list(os.environ):
            if key.startswith(("POE2_", "LEVELGEN_")) or key == "QUEST_OBJECTS_OUT":
                del os.environ[key]
        os.environ.update(Game_POE2_BUILD=profile, POE2_BUNDLES=str(args.bundles), POE2_STEAMDUMP=str(steamdump), POE2_LEVELGEN=str(levelgen),
                          POE2_CACHE=str((stage if args.keep else root) / "cache"), POE2_STRICT_GENERATION="1",
                          LEVELGEN_POE2_BUNDLES=str(args.bundles), LEVELGEN_OOZ=str(OOZ / "ooz_worker.mjs"))
        outputs = generate(root, stage, steps, build)
        manifest = {"profile": profile, "steamBuild": build, "partial": args.through != STEPS[-1], "steps": steps, "files": outputs}
        (stage / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
        (root / "data").rename(stage / "data")
    print(f"Staged {len(outputs)} files in {stage / 'data'}. Live data is unchanged.")


if __name__ == "__main__":
    main()
