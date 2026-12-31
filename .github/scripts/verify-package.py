"""Check the downloaded publish output against the archive before upload."""

import json
import sys
import tarfile
from pathlib import Path, PurePosixPath


def check(publish, archive):
    workshop = archive.name.endswith("_workshop.tar.gz")
    client = "-Client-" in archive.name
    required = {"DedicatedServer.dll", "DedicatedServer.deps.json",
                "BarotraumaCore.dll", "Farseer.NetStandard.dll"}
    required.update(p.relative_to(publish).as_posix()
                    for p in (publish / "HttpContent").rglob("*") if p.is_file())
    if client:
        required.update({"Barotrauma.dll", "Barotrauma.deps.json"})

    if workshop:
        # Standalone servers cannot rely on the game's installed runtime.
        # Follow the resolved assets, including HarmonyX, MonoMod and Cecil.
        deps = json.loads((publish / "DedicatedServer.deps.json").read_text(encoding="utf-8-sig"))
        target = deps["targets"][deps["runtimeTarget"]["name"]]
        for library in target.values():
            for kind in ("runtime", "native"):
                required.update(PurePosixPath(asset).name for asset in library.get(kind, {}))
        required.update({"workshop", "DedicatedServer.runtimeconfig.json",
                         "Publicized/BarotraumaCore.dll", "Publicized/DedicatedServer.dll",
                         "Publicized/Farseer.NetStandard.dll"})
        launcher = "DedicatedServer.exe" if "-windows-" in archive.name else "DedicatedServer"
        required.add(launcher)

    with tarfile.open(archive, "r:gz") as package:
        files = {PurePosixPath(m.name).as_posix(): m for m in package if m.isfile()}
        missing = sorted(name for name in required if name not in files or not files[name].size)
        if missing:
            raise SystemExit(f"{archive.name} missing or empty files: {', '.join(missing)}")
        if workshop:
            if not files[launcher].mode & 0o111:
                raise SystemExit(f"{archive.name} lost the executable bit on {launcher}")
        else:
            # Overlay patches must leave the installed framework and user settings alone.
            unexpected = sorted(name for name in files if name.startswith("System.")
                                or name.endswith((".runtimeconfig.json", ".exe"))
                                or name in {"DedicatedServer", "Barotrauma", "HTTPPanelSettings.xml",
                                            "config_player.xml", "serversettings.xml", "workshop"})
            if unexpected:
                raise SystemExit(f"{archive.name} unexpected overlay files: {', '.join(unexpected)}")

    print(f"Verified {archive.name} ({len(files)} files)")


if __name__ == "__main__":
    check(Path(sys.argv[1]), Path(sys.argv[2]))
