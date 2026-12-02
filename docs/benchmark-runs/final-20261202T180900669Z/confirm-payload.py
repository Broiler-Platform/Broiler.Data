"""Repeat the existing payload diagnostic in fresh workers to obtain seven observations."""
import json
from pathlib import Path
import runpy
import subprocess
import sys
import time

root = Path.cwd()
out = Path(sys.argv[1]).resolve()
manifest = out / "campaign-runs.json"
runs = json.loads(manifest.read_text(encoding="utf-8"))
if "full" not in runs or any(record["status"] == "active" for record in runs.values()):
    raise SystemExit("Wait for the main campaign to finish.")

runner = root / "Broiler.Data/eng/run-payload.py"
probe = root / "Broiler.Mail/eng/Broiler.Mail.StorageProbe/bin/Release/net10.0/Broiler.Mail.StorageProbe.dll"
for trial in range(2, 8):
    name = f"payload-repeat-{trial}"
    command = [sys.executable, str(runner), str(out/name), "--mail-app", str(probe)]
    record = {"command": command, "status": "active"}
    runs[name] = record
    print(name, flush=True)
    with (out / f"{name}.log").open("x", encoding="utf-8") as file:
        manifest.write_text(json.dumps(runs, indent=2), encoding="utf-8")
        start = time.monotonic()
        result = subprocess.run(command, stdout=file, stderr=subprocess.STDOUT)
    record.update(status="passed" if result.returncode == 0 else f"failed/partial: exit {result.returncode}",
                  seconds=round(time.monotonic()-start, 3))
    manifest.write_text(json.dumps(runs, indent=2), encoding="utf-8")
    if result.returncode != 0:
        break  # Freezes the completed samples without retrying an unchanged resource failure.

native = root / "Broiler.Data/tests/Broiler.Data.NativeSqliteBenchmark/bin/Release/sqlite_bench.exe"
shared = runpy.run_path(str(root / "Broiler.Data/eng/run-benchmarks.py"))
label = "native-c-variant-a"
command = [str(native), "--iterations", "7", "--variant", "A", "--compile-options"]
record = {"command": command, "status": "active"}
runs[label] = record
print(label, flush=True)
manifest.write_text(json.dumps(runs, indent=2), encoding="utf-8")
start = time.monotonic()
record["status"] = shared["run_worker"](command, out/f"{label}.log", 180)
record["seconds"] = round(time.monotonic()-start, 3)
manifest.write_text(json.dumps(runs, indent=2), encoding="utf-8")
with (out/f"{label}.jsonl").open("x", encoding="utf-8") as file:
    for line in (out/f"{label}.log").read_text(encoding="utf-8", errors="replace").splitlines():
        if line.startswith("RAW_NATIVE "):
            file.write(json.dumps(json.loads(line.removeprefix("RAW_NATIVE "))) + "\n")
