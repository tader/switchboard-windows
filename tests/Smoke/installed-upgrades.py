"""Exercise three fixture-only Switchboard packages on a disposable Windows runner."""
import argparse
import http.server
import json
import os
from pathlib import Path
import shutil
import subprocess
import struct
import threading
import time
import zipfile


def run(*command):
    subprocess.run(list(map(str, command)), check=True, timeout=300)


def wait_for(description, probe, timeout=90):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result := probe():
            return result
        time.sleep(0.25)
    raise RuntimeError(f"Timed out waiting for {description}")


def main(root, rid):
    versions = ["1.0.0", "1.0.1", "1.0.2"]
    app_root = Path(os.environ["LOCALAPPDATA"]) / "Switchboard.AppUpgradeFixture"
    app_root.mkdir()
    staging = app_root / "UpdateDownloads"
    events_file = app_root / "events.jsonl"
    root.mkdir()
    install = root / "installed"
    executable = install / "current" / "Switchboard.exe"
    private_key = root / "fixture-key.pem"
    public_key = Path("Assets/update-public-key.pem")
    original_key = public_key.read_bytes() if public_key.exists() else None
    run("openssl", "ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", private_key)
    run("openssl", "ec", "-in", private_key, "-pubout", "-out", public_key)
    tools = root / "tools"
    try:
        run("dotnet", "tool", "install", "vpk", "--version", "1.2.161", "--tool-path", tools)
        for version in versions:
            published = root / f"app-{version}"
            run("dotnet", "publish", "src/Switchboard/Switchboard.csproj", "-c", "Release",
                "-r", rid, "--self-contained", "true", "-p:ReleaseUpdatesEnabled=true",
                "-p:AppUpgradeFixture=true", f"-p:Version={version}", "-o", published)
            run(tools / "vpk.exe", "pack", "--packId", "Switchboard.AppUpgradeFixture",
                "--packVersion", version, "--packDir", published, "--mainExe", "Switchboard.exe",
                "--channel", rid, "--runtime", rid, "--outputDir", root / version)
            feed = root / version / f"releases.{rid}.json"
            run("openssl", "dgst", "-sha256", "-sign", private_key, "-out", str(feed) + ".sig", feed)
    finally:
        private_key.unlink(missing_ok=True)
        if original_key is None:
            public_key.unlink(missing_ok=True)
        else:
            public_key.write_bytes(original_key)

    target = versions[0]
    stall_package = False
    package_requested = threading.Event()
    release_request = threading.Event()

    class Feed(http.server.SimpleHTTPRequestHandler):
        def do_GET(self):
            if self.path.endswith(".nupkg") and stall_package:
                package_requested.set()
                release_request.wait(90)
                self.close_connection = True
                return
            super().do_GET()

        def translate_path(self, path):
            return str(root / target / Path(super().translate_path(path)).name)

    def events():
        if not events_file.exists():
            return []
        contents = events_file.read_bytes()
        last_newline = contents.rfind(b"\n")
        return [json.loads(line) for line in contents[:last_newline + 1].splitlines()]

    def phase(name, version, after=0):
        for event in events()[after:]:
            if event["phase"] == "error" and name != "error":
                raise RuntimeError(event["error"])
            if event["phase"] == name and event["version"] == version:
                return event
        return None

    def inventory():
        return sorted(item.name for item in staging.iterdir()) if staging.exists() else []

    def stop(event):
        run("taskkill", "/PID", event["pid"], "/F")

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Feed)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    (app_root / "feed-port").write_text(str(server.server_port), encoding="ascii")
    runtime = root / "runtime"
    (runtime / "bin").mkdir(parents=True)
    (runtime / "updater").mkdir()
    shutil.copyfile(shutil.which("node"), runtime / "bin" / "node.exe")
    shutil.copyfile(Path(__file__).with_name("installed-upgrade-supervisor.ts"),
                    runtime / "updater" / "desktop.ts")
    (app_root / "Data").mkdir()
    (app_root / "settings.json").write_text(json.dumps({
        "Configured": True, "StartServer": True, "AutomaticAppChecks": True, "RuntimePath": str(runtime)
    }), encoding="utf-8")
    legacy_task = "SwitchboardAppUpgradeLegacyFixture"
    os.environ["APP_UPGRADE_FIXTURE_EXE"] = str(executable)
    os.environ["APP_UPGRADE_FIXTURE_DATA"] = str(app_root)
    setup = next((root / target).glob("*Setup.exe"))
    try:
        run(setup, "--silent", "--installto", install, "--log", root / "setup.log")
        if not executable.is_file():
            raise RuntimeError(f"Silent Velopack install did not create {executable}")
        if not phase("launch", versions[0]):
            subprocess.Popen([executable])
        current = wait_for("the installed baseline launch", lambda: phase("launch", versions[0]))
        assert Path(current["executable"]).samefile(executable), current

        stall_package = True
        target = versions[1]
        if not package_requested.wait(60):
            raise RuntimeError(f"Installer never requested the package. App events: {events()}")
        abandoned = inventory()
        assert len(abandoned) == 1, abandoned
        assert (staging / abandoned[0] / f"releases.{rid}.json").is_file()
        print(f"Interrupted {versions[0]} -> {versions[1]} staging: {abandoned}", flush=True)
        run("pwsh", "-NoProfile", "-Command", f"""
          $ErrorActionPreference = 'Stop'
          $principal = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType S4U
          $argument = '--legacy-transfer-fixture "' + $env:APP_UPGRADE_FIXTURE_DATA + '"'
          $action = New-ScheduledTaskAction -Execute $env:APP_UPGRADE_FIXTURE_EXE -Argument $argument
          Register-ScheduledTask -TaskName '{legacy_task}' -Action $action -Principal $principal | Out-Null
          Start-ScheduledTask -TaskName '{legacy_task}'
        """)
        legacy = wait_for("legacy-format transfer", lambda: phase("legacy-transfer", versions[0]))
        assert legacy["userSid"] == current["userSid"] and legacy["session"] != current["session"], (legacy, current)
        legacy_entries = legacy["transfers"]
        assert len(legacy_entries) == 2 and set(abandoned) < set(legacy_entries), legacy
        stop(current)
        assert inventory() == legacy_entries
        target = versions[0]
        stall_package = False
        release_request.set()
        after = len(events())
        subprocess.Popen([executable])
        current = wait_for("launch alongside the legacy writer", lambda: phase("launch", versions[0], after))
        sweep = wait_for("startup sweep alongside the legacy writer",
                         lambda: phase("startup-sweep", versions[0], after))
        assert sweep["transfers"] == legacy_entries, sweep
        print(f"Launch alongside legacy writer preserved: {legacy_entries}", flush=True)
        stop(legacy)
        stop(current)
        after = len(events())
        subprocess.Popen([executable])
        current = wait_for("restart after interruption", lambda: phase("launch", versions[0], after))
        assert current["transfers"] == legacy_entries, current
        sweep = wait_for("startup reclamation", lambda: phase("startup-sweep", versions[0], after))
        assert sweep["transfers"] == [], sweep
        print("Restart after both writers exited staging: []", flush=True)

        wait_for("the fixture supervisor to become ready", lambda: phase("runtime-ready", versions[0], after))
        authentic = next((root / versions[1]).glob("*-full.nupkg"))
        cached = install / "packages" / authentic.name
        shutil.copyfile(authentic, cached)
        with zipfile.ZipFile(cached) as archive:
            binary = next(entry for entry in archive.infolist() if entry.filename.endswith("/Switchboard.exe"))
        with cached.open("r+b") as package:
            package.seek(binary.header_offset + 26)
            name_length, extra_length = struct.unpack("<HH", package.read(4))
            offset = binary.header_offset + 30 + name_length + extra_length + binary.compress_size // 2
            package.seek(offset)
            original = package.read(1)
            package.seek(offset)
            package.write(bytes([original[0] ^ 1]))
        assert cached.stat().st_size == authentic.stat().st_size
        after = len(events())
        target = versions[1]
        rejected = wait_for("rejection of the same-size cached package",
                            lambda: phase("error", versions[0], after))
        target = versions[0]
        assert "The local Velopack package failed verification." in rejected["error"], rejected
        assert rejected["pid"] == current["pid"] and rejected["runtimeRunning"], rejected
        assert all(e["phase"] not in ("stop-runtime", "apply") for e in events()[after:])
        print("Same-size corrupt cache rejected with the supervisor still running.", flush=True)
        wait_for("failed transfer cleanup", lambda: not inventory())
        shutil.copyfile(authentic, cached)
        print(f"Seeded matching Velopack cache: {cached.name}", flush=True)

        for previous, version in zip(versions, versions[1:]):
            after = len(events())
            target = version
            apply = wait_for(f"pre-apply inventory for {previous}", lambda: phase("apply", previous, after))
            assert apply["pid"] == current["pid"] and apply["transfers"] == [], apply
            current = wait_for(f"automatic relaunch of {version}", lambda: phase("launch", version, after))
            assert Path(current["executable"]).samefile(executable), current
            assert current["pid"] != apply["pid"] and current["transfers"] == [], current
            print(f"{previous} -> {version}: before apply {apply['transfers']}, after relaunch {current['transfers']}", flush=True)
        stop(current)
    finally:
        release_request.set()
        server.shutdown()
        subprocess.run(["schtasks", "/Delete", "/TN", legacy_task, "/F"], capture_output=True, timeout=15)
        if events_file.exists():
            evidence = events_file.read_text(encoding="utf-8")
            (root / "events.jsonl").write_text(evidence, encoding="utf-8")
            print(evidence, flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    parser.add_argument("rid", choices=["win-x64", "win-arm64"])
    args = parser.parse_args()
    main(args.output.resolve(), args.rid)
