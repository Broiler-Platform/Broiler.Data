"""Run matched Release checkpoint probes with bounded resources and preserve JSONL."""

import argparse
import json
import os
from pathlib import Path
import runpy
import tempfile

here = Path(__file__).parent
shared = runpy.run_path(str(here / "run-benchmarks.py"))
identity = runpy.run_path(str(here / "run-optimization.py"))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--million", action="store_true")
    parser.add_argument("--mail", type=Path, help="Release Mail StorageProbe assembly")
    args = parser.parse_args()
    root = shared["ROOT"]
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    os.environ["DOTNET_GCHeapHardLimit"] = "30000000"
    manifest = {
        "data": identity["source_identity"](root),
        "environment": shared["environment"](Path(tempfile.gettempdir())),
        "limits": {"managed_heap_mib": 768, "sampled_disk_mib": 384, "worker_seconds": 150},
        "runs": {},
    }

    def save():
        (output / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")

    def run(label, assembly, arguments):
        with tempfile.TemporaryDirectory(prefix="broiler-c2-", ignore_cleanup_errors=True) as work:
            target = output / f"{label}.jsonl"
            command = ["dotnet", str(assembly), *arguments(work, target)]
            print(label, flush=True)
            manifest["runs"][label] = {"command": command, "status": "active"}
            save()
            status = shared["run_worker"](command, output / f"{label}.log", 150, Path(work), 384 * 1024**2)
            manifest["runs"][label]["status"] = status
            save()
            if status != "passed" and label not in ("1000000-small", "mail-100000"):
                raise RuntimeError(f"{label}: {status}")
            if status != "passed" and status.startswith("failed:") and "OutOfMemory" not in (
                    output / f"{label}.log").read_text(encoding="utf-8", errors="replace"):
                raise RuntimeError(f"{label}: {status}")

    cohorts = [(rows, shape) for rows in (1000, 10000, 100000) for shape in ("small", "mixed", "blob")]
    if args.million:
        cohorts.append((1000000, "small"))
    for rows, shape in cohorts:
        run(f"{rows}-{shape}", shared["JIT"],
            lambda work, target: ["--checkpoint-matrix", work, str(target), str(rows), shape])
    if args.mail:
        manifest["mail"] = identity["source_identity"](root.parent / "Broiler.Mail")
        child = root / "tests/Broiler.Data.CrashTest/bin/Release/net10.0/Broiler.Data.CrashTest.dll"
        for rows, trials in ((10000, 3), (100000, 1)):
            for trial in range(trials):
                label = f"mail-{rows}-{trial + 1}" if trials > 1 else f"mail-{rows}"
                run(label, args.mail.resolve(),
                    lambda work, target: ["--checkpoint-mail", work, str(target), str(rows), str(child)])


if __name__ == "__main__":
    main()
