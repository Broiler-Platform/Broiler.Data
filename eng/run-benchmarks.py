"""Run benchmark workers sequentially, retaining completed samples and explicit failures."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import platform
import shutil
import statistics
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
JIT = ROOT / "tests/Broiler.Data.Benchmark/bin/Release/net10.0/Broiler.Data.Benchmark.dll"
ENGINES = ("journal", "snapshot", "sqlite-delete", "sqlite-wal")


def environment(root):
    cpu = platform.processor()
    ram = None
    if os.name == "nt":
        import winreg
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as key:
            cpu = winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
        memory = (ctypes.c_uint64 * 8)()
        memory[0] = ctypes.sizeof(memory)
        if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(memory)):
            ram = memory[1]
    return {"cpu": cpu, "ram_bytes": ram, "os": platform.platform(),
            "logical_processors": os.cpu_count(), "filesystem_root": str(root),
            "free_storage_bytes": shutil.disk_usage(root).free,
            "dotnet_sdk": subprocess.check_output(["dotnet", "--version"], text=True).strip()}


def run_worker(command, log, timeout, work=None, budget=None):
    flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
    start = time.monotonic()
    with log.open("x", encoding="utf-8") as output:
        try:
            process = subprocess.Popen(command, stdout=output, stderr=subprocess.STDOUT, creationflags=flags)
        except OSError as error:
            return f"unavailable: {error}"
        try:
            while True:
                try:
                    code = process.wait(timeout=0.25)
                    return "passed" if code == 0 else f"failed: exit {code}"
                except subprocess.TimeoutExpired:
                    if time.monotonic() - start > timeout:
                        return "incomplete: worker deadline"
                    if work is not None and working_size(work) > budget:
                        return "incomplete: work-directory size limit"
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=10)


def working_size(work):
    total = 0
    for file in work.rglob("*"):
        try:
            if file.is_file():
                total += file.stat().st_size
        except FileNotFoundError:
            continue
    return total


def startup(launch, engine, mode, output, root, timeout):
    flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
    with tempfile.TemporaryDirectory(prefix="broiler-startup-", dir=root) as work:
        with output.open("x", encoding="utf-8") as export:
            for trial in range(8):
                command = launch + ["--benchmark-startup", engine, str(Path(work) / f"{trial}.db")]
                start = time.perf_counter()
                try:
                    child = subprocess.run(command, capture_output=True, text=True, timeout=timeout,
                                           creationflags=flags, check=True)
                    result = json.loads(child.stdout)
                except (OSError, ValueError, subprocess.SubprocessError) as error:
                    export.write(json.dumps({"status": "failed", "error": str(error)}) + "\n")
                    return "failed: startup child"
                result.update({"mode": mode, "engine": engine, "trial": trial,
                               "process_elapsed_ms": (time.perf_counter() - start) * 1000,
                               "cache": "uncontrolled-first" if trial == 0 else "repeated-launch",
                               "entry_bytes": Path(launch[-1]).stat().st_size})
                export.write(json.dumps(result) + "\n")
    return "passed"


def compare(output, baseline, threshold):
    def index(path):
        result = {}
        for file in path.glob("*.jsonl"):
            for line in file.read_text(encoding="utf-8").splitlines():
                try:
                    row = json.loads(line)
                    samples = row.get("Samples")
                    if row["Status"] == "passed" and samples and len(samples) >= 7:
                        key = tuple(row[name] for name in ("Profile", "Engine", "Runtime", "Rows", "Operation"))
                        result[key] = statistics.median(sample["Milliseconds"] for sample in samples)
                except (ValueError, KeyError):
                    continue
        return result
    old, new = index(baseline), index(output)
    return [{"case": key, "baseline_ms": old[key], "current_ms": value, "change": value / old[key] - 1}
            for key, value in new.items() if old.get(key, 0) > 0 and value > old[key] * (1 + threshold)]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("profile", choices=["QUICK", "STANDARD", "EXTENDED", "FULL"])
    parser.add_argument("output", type=Path)
    parser.add_argument("--engine", action="append", choices=ENGINES)
    parser.add_argument("--aot", type=Path)
    parser.add_argument("--aot-only", action="store_true")
    parser.add_argument("--native", type=Path)
    parser.add_argument("--recovery", type=Path, help="path to the Release CrashTest DLL")
    parser.add_argument("--legacy-mail", action="store_true")
    parser.add_argument("--mail-app", type=Path, help="path to the optional Broiler.Mail StorageProbe DLL")
    parser.add_argument("--no-matrix", "--mail-only", dest="no_matrix", action="store_true")
    parser.add_argument("--mail-rows", action="append", type=int, help="override Mail application dataset sizes")
    parser.add_argument("--startup", action="store_true")
    parser.add_argument("--work-dir", type=Path, default=Path(tempfile.gettempdir()))
    parser.add_argument("--worker-seconds", type=float, default=360)
    parser.add_argument("--worker-mib", type=int, default=1536)
    parser.add_argument("--baseline", type=Path)
    parser.add_argument("--threshold", type=float, default=0.20)
    args = parser.parse_args()
    args.output = args.output.resolve()
    args.output.mkdir(parents=True, exist_ok=False)
    args.work_dir.mkdir(parents=True, exist_ok=True)
    records = {"profile": args.profile, "limits": {"seconds": args.worker_seconds, "mib": args.worker_mib},
               "environment": environment(args.work_dir), "runs": {}}

    def save():
        (args.output / "manifest.json").write_text(json.dumps(records, indent=2), encoding="utf-8")

    def record(label, command, work=None):
        print(f"Running {label}", flush=True)
        records["runs"][label] = {"command": command, "status": "incomplete: worker active"}
        save()
        status = run_worker(command, args.output / f"{label}.log", args.worker_seconds,
                            work, args.worker_mib * 1024**2)
        records["runs"][label]["status"] = status
        save()

    launches = ([("JIT", ["dotnet", str(JIT)])] if not args.aot_only else []) + (
                [("AOT", [str(args.aot.resolve())])] if args.aot else [])
    for mode, launch in launches if not args.no_matrix else []:
        for engine in args.engine or ENGINES:
            label = f"{mode}-{engine}"
            with tempfile.TemporaryDirectory(prefix="broiler-matrix-", dir=args.work_dir) as work:
                record(label, launch + ["--matrix", str(args.output / f"{label}.jsonl"), work,
                                        args.profile, engine], Path(work))
            if args.startup and engine in ("journal", "sqlite-delete"):
                name = f"startup-{label}"
                records["runs"][name] = {"status": startup(launch, engine, mode,
                    args.output / f"{name}.jsonl", args.work_dir, args.worker_seconds)}
                save()

    if not args.aot:
        records["runs"]["AOT"] = {"status": "not executed: no executable supplied"}
    if args.native:
        record("native-c", [str(args.native.resolve()), "--iterations", "7", "--variant", "B", "--compile-options"])
        lines = (args.output / "native-c.log").read_text(encoding="utf-8", errors="replace").splitlines()
        with (args.output / "native-c.jsonl").open("x", encoding="utf-8") as raw:
            for line in lines:
                if line.startswith("RAW_NATIVE "):
                    raw.write(json.dumps(json.loads(line.removeprefix("RAW_NATIVE "))) + "\n")
        record("native-managed-reference", ["dotnet", str(JIT), "--sqlite-variants", "--iterations", "7"])
    elif args.profile == "FULL":
        records["runs"]["native-c"] = {"status": "not executed: no native executable supplied"}

    if args.legacy_mail or args.profile == "FULL":
        record("synthetic-mail", ["dotnet", str(JIT), "--mail-workload", "--iterations", "7"])
    if args.mail_app:
        for size in args.mail_rows or ([100] if args.profile == "QUICK" else [10_000, 100_000]):
            for backend in ("sqlite", "journal"):
                label = f"mail-app-{backend}-{size}"
                with tempfile.TemporaryDirectory(prefix="broiler-mail-bench-", dir=args.work_dir) as work:
                    record(label, ["dotnet", str(args.mail_app.resolve()), "--mail-benchmark", backend, str(size),
                                   work, str(args.output / f"{label}.jsonl")], Path(work))
    if args.recovery:
        with tempfile.TemporaryDirectory(prefix="broiler-recovery-", dir=args.work_dir) as work:
            record("journal-recovery", ["dotnet", str(JIT), "--recovery-matrix", str(args.recovery.resolve()),
                                        str(args.output / "recovery.jsonl"), work], Path(work))
    elif args.profile in ("EXTENDED", "FULL"):
        records["runs"]["journal-recovery"] = {"status": "not executed: no CrashTest assembly supplied"}

    if args.baseline:
        records["regression_advisories"] = compare(args.output, args.baseline, args.threshold)
    save()
    return int(any(run["status"].startswith(("failed", "incomplete")) for run in records["runs"].values()))


if __name__ == "__main__":
    raise SystemExit(main())
