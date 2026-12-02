"""Run matched Release optimization probes and preserve raw results and source identity."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import tempfile

shared = runpy.run_path(str(Path(__file__).with_name("run-benchmarks.py")))
root = shared["ROOT"]


def source_identity(repo):
    git_dir = repo / ".git"
    head = subprocess.run(["git", f"--git-dir={git_dir}", f"--work-tree={repo}", "rev-parse", "HEAD"],
                          capture_output=True, text=True)
    if head.returncode != 0 and git_dir.is_file():
        location = (repo / git_dir.read_text().split(":", 1)[1].strip()).resolve()
        head = subprocess.run(["git", f"--git-dir={location}", f"--work-tree={repo}", "rev-parse", "HEAD"],
                              capture_output=True, text=True, check=True)
    digest = hashlib.sha256()
    for path in sorted([*repo.joinpath("src").rglob("*"), *repo.glob("Directory.*.props")]):
        relative = path.relative_to(repo)
        if path.suffix not in {".cs", ".csproj", ".props", ".targets"} or {"obj", "bin"} & set(relative.parts):
            continue
        digest.update(relative.as_posix().encode() + b"\0" + path.read_bytes() + b"\0")
    return {"head": head.stdout.strip(), "production_source_sha256": digest.hexdigest()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("mail_probe", type=Path)
    parser.add_argument("--bounded-mail", action="store_true")
    parser.add_argument("--payload", action="store_true")
    params = parser.parse_args()
    output = params.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    os.environ["DOTNET_GCHeapHardLimit"] = "20000000"
    manifest = {"data": source_identity(root), "mail": source_identity(root.parent / "Broiler.Mail"),
                "environment": shared["environment"](Path(tempfile.gettempdir())), "runs": {},
                "managed_heap_mib": 512, "disk_mib": 192}
    def worker(label, assembly, args, timeout):
        with tempfile.TemporaryDirectory(prefix="broiler-opt-", ignore_cleanup_errors=True) as work:
            target = output / f"{label}.jsonl"
            cmd = ["dotnet", str(assembly), *args(work, target)]
            manifest["runs"][label] = {"command": cmd, "seconds": timeout, "status": "active"}
            save()
            print(label, flush=True)
            result = shared["run_worker"](cmd, output / f"{label}.log", timeout, Path(work), 192*1024**2)
            manifest["runs"][label]["status"] = result
            save()
            if result != "passed" and label != "mail-100000":
                raise RuntimeError(f"{label}: {result}")
    def save():
        (output / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    worker("queries-membership", shared["JIT"], lambda work, target: ["--optimization", work, str(target)], 120)
    for i in range(3):
        worker(f"mail-10000-{i+1}", params.mail_probe.resolve(),
               lambda work, target: ["--optimization-mail", work, str(target), "10000"], 120)
        if params.payload:
            worker(f"payload-{i+1}", shared["JIT"], lambda work, target: ["--payload", str(target), work, "journal", "24"], 120)
    if params.bounded_mail:
        worker("mail-100000", params.mail_probe.resolve(),
               lambda work, target: ["--optimization-mail", work, str(target), "100000"], 90)


if __name__ == "__main__":
    main()
