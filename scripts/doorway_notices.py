"""Run from JellyfinPlugin/doorway after build.sh to stage third-party notices."""
from collections import defaultdict
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess


def go(*args, **env):
    return subprocess.check_output(["go", *args], text=True, env={
        **os.environ, "GOTOOLCHAIN": "go1.27.4", "CGO_ENABLED": "0", "GOARM": "7",
        "GOFLAGS": "-mod=readonly", **env,
    })


def notices(folder):
    return [path for path in folder.iterdir() if path.is_file() and not path.is_symlink()
            and not path.name.endswith(".go")
            and re.fullmatch(r"(licen[sc]e|copying|notice)([._-].*)?", path.name, re.I)]


def packages(target):
    system, arch = target.split("-")
    data = go("list", "-deps", "-json=Dir,Module,Standard", "-modfile=.build.mod",
              "-tags", Path("build-tags.txt").read_text().strip(), "./cmd/kale-doorway",
              GOOS=system, GOARCH=arch)
    decoder = json.JSONDecoder()
    pos = 0
    while pos < len(data):
        if data[pos].isspace():
            pos += 1
        else:
            item, pos = decoder.raw_decode(data, pos)
            if not item.get("Standard") and not item["Module"].get("Main"):
                yield item


def main():
    pins = Path("../src/Jellyfin.Plugin.Kale/Share/DoorwayPins.cs").read_text()
    version = re.search(r'const string Version = "([0-9.]+)"', pins)[1]
    output = Path("../dist/doorway") / version
    files = {}
    totals = defaultdict(set)
    standard = Path(go("env", "GOROOT").strip()) / "LICENSE"
    files[("Go " + go("env", "GOVERSION").strip(), "LICENSE")] = standard
    targets = re.findall(r'\["([a-z0-9-]+)"\] = "([0-9a-f]{64})"', pins)
    if not targets:
        raise SystemExit("Missing helper pins")
    for target, digest in targets:
        binary = output / ("kale-doorway-" + target + (".exe" if target.startswith("windows-") else ""))
        if hashlib.sha256(binary.read_bytes()).hexdigest() != digest:
            raise SystemExit(f"Unverified build for {target}")
        linked = set(re.findall(r"^\s*dep\s+(\S+)\s+", go("version", "-m", str(binary)), re.M))
        for item in packages(target):
            module = item["Module"]
            name = module["Path"]
            totals[target].add(name)
            root = Path(module["Dir"]).resolve()
            label = name + " " + module["Version"]
            if module.get("Replace"):
                if name != "gvisor.dev/gvisor" or root != Path(".gvisor-patched").resolve():
                    raise SystemExit(f"Check replacement for {name}")
                label += " (modified by Kale, see patches/gvisor)"
            folder = Path(item["Dir"]).resolve()
            if not folder.is_relative_to(root):
                raise SystemExit(f"Unexpected package location in {name}")
            found = False
            while True:
                for path in notices(folder):
                    files[(label, path.relative_to(root).as_posix())] = path
                    found = True
                if folder == root:
                    break
                folder = folder.parent
            if not found:
                raise SystemExit(f"Missing notices for {name}")
        if linked - totals[target]:
            raise SystemExit(f"Module inventory incomplete for {target}")

    blocks = ["Kale doorway " + version + " • Third-party notices"]
    for (label, relative), path in sorted(files.items()):
        blocks.append(f"{label} — {relative}\n\n{path.read_text(encoding='utf-8').rstrip()}")
    (output / "THIRD-PARTY-NOTICES.txt").write_text("\n\n".join(blocks) + "\n", encoding="utf-8")
    print(len(targets), "builds,", len(set.union(*totals.values())), "modules plus Go,", len(files), "notices")


if __name__ == "__main__":
    main()
