#!/usr/bin/env python3
"""Copy the licenses from the exact packages and runtime used for the app."""
import json
from pathlib import Path
import shutil
import sys


def copy_notice(candidates, filenames, destination):
    for directory in candidates:
        if not directory.is_dir():
            continue
        for child in directory.iterdir():
            if child.is_file() and child.name.lower() in filenames:
                shutil.copyfile(child, destination)
                return
    raise SystemExit(f"Could not find {destination.name} in the active .NET distribution")


assets_path, netcore_root, resources_path = map(Path, sys.argv[1:])
assets = json.loads(assets_path.read_text())
resources = resources_path / "Licenses"
resources.mkdir()
package_folders = [Path(path) for path in assets["packageFolders"]]
for name, component in (("SkiaSharp", "SkiaSharp"), ("SkiaSharp.NativeAssets.macOS", "SkiaSharp-macOS")):
    package, = (entry for key, entry in assets["libraries"].items() if key.split("/")[0] == name)
    roots = [folder / package["path"] for folder in package_folders]
    copy_notice(roots, {"license.txt"}, resources / f"{component}-MIT.txt")
    if name.endswith(".macOS"):
        copy_notice(roots, {"third-party-notices.txt"}, resources / "SkiaSharp-Third-Party-Notices.txt")

runtime = json.loads((resources_path / "Backend/Kokomi.Backend.runtimeconfig.json").read_text())
version, = (item["version"] for item in runtime["runtimeOptions"]["includedFrameworks"]
            if item["name"] == "Microsoft.NETCore.App")
runtime_sources = [folder / "microsoft.netcore.app.runtime.osx-arm64" / version for folder in package_folders]
runtime_sources += [netcore_root / "shared/Microsoft.NETCore.App" / version,
                    netcore_root, netcore_root.parent / "share/doc/dotnet"]
copy_notice(runtime_sources, {"license.txt"}, resources / "dotnet-MIT.txt")
copy_notice(runtime_sources, {"third-party-notices.txt", "thirdpartynotices.txt"},
            resources / "dotnet-Third-Party-Notices.txt")

root = Path(__file__).resolve().parents[1]
for notice in (root / "assets/tokenizer/licenses").glob("*.txt"):
    shutil.copyfile(notice, resources / notice.name)
shutil.copyfile(root / "assets/tokenizer/来源与许可.txt", resources / "Tokenizer-Attribution.txt")
shutil.copyfile(root / "NOTICE.md", resources_path / "NOTICE.md")
