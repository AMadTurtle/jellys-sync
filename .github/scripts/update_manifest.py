#!/usr/bin/env python3
"""Release helpers for the GitHub workflow.

  update_manifest.py notes <version>                  print the changelog entry for <version>
  update_manifest.py manifest <version> <url> <md5>   add <version> to manifest.json (newest first)

Plugin details (guid, name, overview, description, owner, category, targetAbi, changelog) come from build.yaml.
"""
import datetime
import json
import pathlib
import re
import sys

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[2]
BUILD = yaml.safe_load((ROOT / "build.yaml").read_text())
MANIFEST = ROOT / "manifest.json"


def short(version: str) -> str:
    """1.3.0.0 -> 1.3"""
    parts = version.split(".")
    while len(parts) > 2 and parts[-1] == "0":
        parts.pop()
    return ".".join(parts)


def changelog_for(version: str) -> str:
    text = " ".join(str(BUILD.get("changelog", "")).split())
    # Entries look like "1.3: ... 1.2: ..."; take the one for this version.
    pattern = rf"(?:^|\s){re.escape(short(version))}:\s*(.*?)(?=\s\d+\.\d+(?:\.\d+)*:\s|$)"
    match = re.search(pattern, text)
    return match.group(1).strip() if match else f"jellys-sync {short(version)}"


def update_manifest(version: str, url: str, md5: str) -> None:
    manifest = json.loads(MANIFEST.read_text()) if MANIFEST.exists() else []
    guid = BUILD["guid"]
    plugin = next((p for p in manifest if p.get("guid") == guid), None)
    if plugin is None:
        plugin = {"guid": guid, "versions": []}
        manifest.append(plugin)

    plugin.update({
        "name": BUILD["name"],
        "overview": BUILD.get("overview", ""),
        "description": " ".join(str(BUILD.get("description", "")).split()),
        "owner": BUILD.get("owner", ""),
        "category": BUILD.get("category", "General"),
    })

    entry = {
        "version": version,
        "changelog": changelog_for(version),
        "targetAbi": BUILD["targetAbi"],
        "sourceUrl": url,
        "checksum": md5,
        "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    versions = [v for v in plugin.get("versions", []) if v.get("version") != version]
    versions.append(entry)
    versions.sort(key=lambda v: [int(x) for x in v["version"].split(".")], reverse=True)
    plugin["versions"] = versions

    MANIFEST.write_text(json.dumps(manifest, indent=2) + "\n")
    print(f"manifest.json: {BUILD['name']} {version} added ({len(versions)} versions listed)")


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "notes":
        print(changelog_for(sys.argv[2]))
    elif len(sys.argv) == 5 and sys.argv[1] == "manifest":
        update_manifest(*sys.argv[2:])
    else:
        sys.exit(__doc__)
