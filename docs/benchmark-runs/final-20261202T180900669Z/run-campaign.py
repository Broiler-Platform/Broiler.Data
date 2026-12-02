"""Reproduce the recorded final campaign using the repository's existing workers."""
import ctypes
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import time

root = Path.cwd()
data = root / "Broiler.Data"
mail = root / "Broiler.Mail"
eng = data / "eng"
out = Path(sys.argv[1]).resolve()
work = out / "work"
work.mkdir(exist_ok=True)
shared = runpy.run_path(str(eng / "run-benchmarks.py"))
py = sys.executable
jit = shared["JIT"]
aot = jit.parent / "win-x64/publish/Broiler.Data.Benchmark.exe"
smoke = data / "tests/Broiler.Data.AotBenchmark/bin/Release/net10.0/win-x64/publish/Broiler.Data.AotBenchmark.exe"
native = data / "tests/Broiler.Data.NativeSqliteBenchmark/bin/Release/sqlite_bench.exe"
sqlite_dll = jit.parent / "runtimes/win-x64/native/e_sqlite3.dll"
child = data / "tests/Broiler.Data.CrashTest/bin/Release/net10.0/Broiler.Data.CrashTest.dll"
mail_probe = mail / "eng/Broiler.Mail.StorageProbe/bin/Release/net10.0/Broiler.Mail.StorageProbe.dll"
os.environ["DOTNET_GCHeapHardLimit"] = "80000000"  # 2 GiB managed heap for matrix workers.

def save(path, values):
    path.write_text(json.dumps(values, indent=2), encoding="utf-8")

sqlite = ctypes.CDLL(str(sqlite_dll))
sqlite.sqlite3_libversion.restype = ctypes.c_char_p
sqlite.sqlite3_compileoption_get.restype = ctypes.c_char_p
options = []
while option := sqlite.sqlite3_compileoption_get(len(options)):
    options.append(option.decode())

vswhere = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft Visual Studio/Installer/vswhere.exe"
vs = subprocess.run([str(vswhere), "-latest", "-products", "*", "-requires",
                     "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-format", "json", "-utf8"],
                    capture_output=True, encoding="utf-8-sig", check=True)
tools = {}
for path in (jit, aot, smoke, native, sqlite_dll, child, mail_probe):
    if path.exists():
        tools[str(path)] = hashlib.sha256(path.read_bytes()).hexdigest()
save(out / "build-environment.json", {
    "sqlite_version": sqlite.sqlite3_libversion().decode(),
    "sqlite_compile_options": options,
    "sqlite_library": str(sqlite_dll),
    "visual_studio": json.loads(vs.stdout),
    "binary_sha256": tools,
    "release": True,
    "matrix_managed_heap_mib": 2048,
})

records = {}
save(out / "campaign-runs.json", records)

def run(label, command, legacy_limit=None):
    cmd = [str(x) for x in command]
    print(label, flush=True)
    records[label] = {"command": cmd, "status": "active"}
    save(out / "campaign-runs.json", records)
    start = time.monotonic()
    if legacy_limit is not None:
        status = shared["run_worker"](cmd, out / f"{label}.log", legacy_limit)
    else:
        with (out / f"{label}.log").open("x", encoding="utf-8") as log:
            p = subprocess.run(cmd, stdout=log, stderr=subprocess.STDOUT)
        status = "passed" if p.returncode == 0 else f"failed/partial: exit {p.returncode}"
    records[label].update(status=status, seconds=round(time.monotonic() - start, 3))
    save(out / "campaign-runs.json", records)

def matrix(label, profile, *extra, seconds=180):
    run(label, [py, eng / "run-benchmarks.py", profile, out / label, "--work-dir", work,
                "--worker-mib", "1536", "--worker-seconds", str(seconds), *extra])

aot_args = ("--aot", aot) if aot.exists() else ()
native_args = ("--native", native) if native.exists() else ()
matrix("standard", "STANDARD", *aot_args, *native_args, "--startup", "--recovery", child, seconds=210)
matrix("quick", "QUICK", *aot_args, seconds=90)
run("optimization", [py, eng / "run-optimization.py", out / "optimization", mail_probe, "--payload", "--bounded-mail"])
run("checkpoint", [py, eng / "run-checkpoints.py", out / "checkpoint", "--million", "--mail", mail_probe])
run("payload", [py, eng / "run-payload.py", out / "payload", "--mail-app", mail_probe])
matrix("mail", "STANDARD", "--no-matrix", "--mail-app", mail_probe,
       "--mail-rows", "100", "--mail-rows", "1000", "--mail-rows", "10000", "--mail-rows", "100000", seconds=210)

for label, args in (
    ("legacy-baseline", ["--iterations", "7"]),
    ("legacy-reopen", ["--profile-reopen"]),
    ("legacy-allocation", ["--alloc-profile"]),
    ("legacy-scaling", ["--scalability"]),
    ("legacy-sqlite-variants", ["--sqlite-variants", "--iterations", "7"]),
):
    run(label, ["dotnet", jit, *args], legacy_limit=180)
for rows in (1000, 10000, 100000):
    for engine in ("v1", "journal"):
        run(f"commit-{engine}-{rows}", ["dotnet", jit, "--journal-c1", engine, rows], legacy_limit=150)
for mode in ("", "--journal"):
    if smoke.exists():
        run("nativeaot-legacy-" + ("journal" if mode else "snapshot"),
            [smoke, "--iterations", "7", "--variant", "BOTH", *([mode] if mode else [])], legacy_limit=120)
run("legacy-mail-storage-probe", ["dotnet", mail_probe], legacy_limit=120)
run("mail-allocation-phase-control", ["dotnet", mail_probe, "--trace-mail-import", work,
    out / "mail-allocation-phase-control.jsonl"], legacy_limit=90)

# FULL's matrix covers the same sizes as the other profiles, plus the combination in one worker.
matrix("full", "FULL", *aot_args, seconds=240)
# Repeat EXTENDED only for engines with completed FULL million-row validation.
full = json.loads((out / "full/manifest.json").read_text(encoding="utf-8"))
for mode in ("JIT", "AOT"):
    completed = []
    for engine in shared["ENGINES"]:
        label = f"{mode}-{engine}"
        rows = out / "full" / (label + ".jsonl")
        if full["runs"].get(label, {}).get("status") != "passed" or not rows.exists():
            continue
        if any(row.get("Rows") == 1000000 and row.get("Operation") == "persisted_state" and row.get("Status") == "passed"
               for row in map(json.loads, rows.read_text().splitlines())):
            completed += ["--engine", engine]
    if completed:
        matrix("extended-" + mode.lower(), "EXTENDED",
               *(("--aot-only", "--aot", aot) if mode == "AOT" else ()), *completed, seconds=240)
    else:
        records["extended-" + mode.lower()] = {
            "status": "not executed: no successful matching million-row FULL cell to repeat"
        }
        save(out / "campaign-runs.json", records)
