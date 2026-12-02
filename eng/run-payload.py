"""Run bounded binary and real Mail payload diagnostics and export raw and flattened measurements."""
import argparse
import csv
import json
import os
from pathlib import Path
import runpy
import tempfile

shared = runpy.run_path(str(Path(__file__).with_name("run-benchmarks.py")))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--mail-app", type=Path)
    parser.add_argument("--max-input-mib", type=int, default=24)
    parser.add_argument("--managed-heap-mib", type=int, default=512)
    parser.add_argument("--disk-mib", type=int, default=192)
    parser.add_argument("--worker-seconds", type=float, default=180)
    args = parser.parse_args()
    if min(args.max_input_mib, args.managed_heap_mib, args.disk_mib, args.worker_seconds) <= 0:
        parser.error("All resource limits must be positive.")
    args.output = args.output.resolve()
    args.output.mkdir(parents=True, exist_ok=False)
    os.environ["DOTNET_GCHeapHardLimit"] = f"{args.managed_heap_mib * 1024**2:X}"
    root = Path(tempfile.gettempdir())
    manifest = {"limits": {"input_mib": args.max_input_mib, "managed_heap_mib": args.managed_heap_mib,
                          "disk_mib": args.disk_mib, "worker_seconds": args.worker_seconds},
                "environment": shared["environment"](root), "runs": {}}

    def save():
        (args.output / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")

    def worker(label, assembly, rest):
        with tempfile.TemporaryDirectory(prefix="broiler-payload-", ignore_cleanup_errors=True) as work:
            output = args.output / f"{label}.jsonl"
            cmd = ["dotnet", str(assembly), *rest(output, Path(work)), str(args.max_input_mib)]
            manifest["runs"][label] = {"command": cmd, "status": "incomplete: worker active"}
            save()
            print(label, flush=True)
            result = shared["run_worker"](cmd, args.output / f"{label}.log", args.worker_seconds,
                                          Path(work), args.disk_mib * 1024**2)
            manifest["runs"][label]["status"] = result
            save()

    for engine in shared["ENGINES"]:
        worker(engine, shared["JIT"], lambda output, work: ["--payload", str(output), str(work), engine])
    if args.mail_app:
        for engine in ("sqlite", "journal"):
            worker(f"mail-{engine}", args.mail_app.resolve(),
                   lambda output, work: ["--payload-mail", engine, str(work), str(output)])
    else:
        manifest["runs"]["mail"] = {"status": "not executed: no Mail probe supplied"}

    data = []
    for path in sorted(args.output.glob("*.jsonl")):
        lines = [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]
        keys = ("Rows", "BodyBytes", "InlineBytes") if path.stem.startswith("mail-") else ("Count", "SeedRows", "BodyBytes", "Indexed")
        verified = {tuple(row.get(key) for key in keys) for row in lines
                    if row["Phase"] == "verified" and row["Status"] == "passed"}
        verified.difference_update(tuple(row.get(key) for key in keys) for row in lines if row["Status"] == "failed")
        for row in lines:
            sample = row.pop("Sample", None)
            if sample:
                row.update(sample)
            row["CaseVerified"] = tuple(row.get(key) for key in keys) in verified
            row["Cohort"] = path.stem
            allocated = row.get("AllocatedBytes")
            logical = row.get("LogicalInputBytes")
            if allocated is not None:
                per_row = row["Phase"] in {"stage", "commit", "fixture", "import_summaries", "store_bodies"}
                count = row.get("Operations") or ((row.get("Count") or row.get("Rows")) if per_row else 1)
                row["AllocatedPerOperation"] = allocated / count if count else None
                if row["Phase"] in {"stage", "import_summaries", "store_bodies"} and logical:
                    row["AllocationAmplification"] = allocated / logical
            data.append(row)
    if data:
        columns = list(dict.fromkeys(key for row in data for key in row))
        with (args.output / "summary.csv").open("x", encoding="utf-8", newline="") as file:
            csv_writer = csv.DictWriter(file, fieldnames=columns)
            csv_writer.writeheader()
            csv_writer.writerows(data)
    save()
    return int(any(val["status"].startswith(("failed", "incomplete")) for val in manifest["runs"].values()))


if __name__ == "__main__":
    raise SystemExit(main())
