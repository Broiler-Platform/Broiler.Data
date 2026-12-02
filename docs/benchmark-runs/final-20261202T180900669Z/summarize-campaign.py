"""Verify the campaign artifacts and export statistics and figures without rerunning workers."""
import collections
import csv
import hashlib
import html
import json
import math
import os
from pathlib import Path
import re
import runpy
import statistics
import subprocess
import sys
import xml.etree.ElementTree as ET

root = Path.cwd()
data = root / "Broiler.Data"
mail = root / "Broiler.Mail"
out = Path(sys.argv[1]).resolve()
eng = data / "eng"
old = data / "docs/benchmark-runs"
baseline = json.loads((out / "baseline.json").read_text(encoding="utf-8-sig"))
original = runpy.run_path(str(eng / "summarize-benchmarks.py"))
identity = runpy.run_path(str(eng / "run-optimization.py"))
issues = []
metrics = collections.defaultdict(list)


def jsonl(path):
    results = []
    for i, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        try:
            results.append(json.loads(line))
        except ValueError as error:
            issue = (str(path), i, str(error))
            if issue not in issues:
                issues.append(issue)
    return results


def summary(values):
    ordered = sorted(values)
    median = statistics.median(ordered)
    return {
        "n": len(ordered),
        "median": median,
        "p95": ordered[math.ceil(0.95 * len(ordered)) - 1],
        "mad": statistics.median(abs(value - median) for value in ordered),
        "min": ordered[0],
        "max": ordered[-1],
    }


def add(suite, engine, runtime, rows, shape, operation, provenance, **measurements):
    for name, value in measurements.items():
        if isinstance(value, (int, float)):
            metrics[(suite, engine, runtime, rows, shape, operation, name)].append((value, provenance))


def payload(path, suite):
    rows = jsonl(path)
    is_mail = path.stem.startswith("mail-")
    fields = ("Rows", "BodyBytes", "InlineBytes") if is_mail else ("Count", "SeedRows", "BodyBytes", "Indexed")
    key = lambda row: tuple(row.get(field) for field in fields)
    verified = {key(row) for row in rows if row["Phase"] == "verified" and row["Status"] == "passed"}
    rejected = {key(row) for row in rows if row["Status"] == "failed"}
    for row in rows:
        if row["Status"] != "observed" or key(row) not in verified - rejected:
            continue
        sample = row.get("Sample") or row
        shape = ",".join(f"{field}={row.get(field)}" for field in fields if field not in ("Rows", "Count"))
        add(suite, row["Engine"], "JIT", row.get("Rows", row.get("Count", 0)), shape, row["Phase"],
            path.relative_to(out).as_posix(), ms=sample.get("Ms"), allocated_bytes=sample.get("AllocatedBytes"),
            peak_working_set=sample.get("PeakWorkingSet"), journal_bytes=sample.get("JournalBytes"),
            file_bytes=sample.get("FileBytes"), loh_bytes=sample.get("LastGcLohBytes"),
            logical_bytes=row.get("LogicalInputBytes"), process_write_bytes=sample.get("ProcessWriteBytes"))


def matrix_records(path):
    rows = jsonl(path)
    passed = {row["Rows"] for row in rows if row["Operation"] == "persisted_state" and row["Status"] == "passed"}
    return [row for row in rows if row["Rows"] in passed and row["Status"] == "passed" and row.get("Samples")]


matrix_data = []
cross_worker = {}
for profile in ("quick", "standard", "full", "extended-jit", "extended-aot"):
    for path in sorted((out / profile).glob("*-*.jsonl")):
        src = path.relative_to(out).as_posix()
        if path.name.startswith(("JIT-", "AOT-")):
            for row in matrix_records(path):
                matrix_data.append(row)
                for sample in row["Samples"]:
                    if sample.get("ResultRows") is not None:
                        key = (row["Profile"], row["Rows"], row["Operation"])
                        digest = (sample["ResultRows"], sample.get("Checksum"))
                        if cross_worker.setdefault(key, digest) != digest:
                            raise ValueError(f"{path}: matrix result mismatch in {key}")
                    ms = sample["Milliseconds"]
                    add(profile, row["Engine"], row["Runtime"], row["Rows"], "", row["Operation"], src,
                        ms=ms, execute_ms=sample["ExecuteMilliseconds"], commit_ms=sample["CommitMilliseconds"],
                        allocated_bytes=sample["AllocatedBytes"], peak_working_set=row["PeakWorkingSet"],
                        footprint_bytes=sample["FootprintBytes"], file_growth_bytes=sample["FileGrowthBytes"],
                        operations_s=row["Operations"]*1000/ms if row["Operations"] and ms else None)
        if path.name.startswith("startup-"):
            for row in jsonl(path):
                if row.get("status") != "failed" and "trial" in row:
                    launch = "repeated_launch" if row["trial"] > 0 else "first_launch"
                    add("startup", row["engine"], row["mode"], 1, "", launch, src,
                        **{k: v for k, v in row.items() if isinstance(v, (int, float)) and k != "trial"})

for path in sorted((out / "mail").glob("mail-app-*.jsonl")):
    rows = jsonl(path)
    verified = {row["Trial"] for row in rows if row["Operation"] == "reopen_page" and row["Status"] == "passed"}
    for row in rows:
        if row["Trial"] >= 0 and row["Trial"] in verified and row["Status"] == "passed":
            add("mail", row["Backend"], "JIT", row["Rows"], "", row["Operation"], path.relative_to(out).as_posix(),
                ms=row["Milliseconds"], allocated_bytes=row["ManagedBytes"], peak_working_set=row["PeakWorkingSet"],
                operations_s=row["Rows"]*1000/row["Milliseconds"] if row["Operation"] == "import" else None)

for folder in [out / "payload", *sorted(out.glob("payload-repeat-*"))]:
    if folder.is_dir():
        for path in sorted(folder.glob("*.jsonl")):
            payload(path, "mail-payload" if path.name.startswith("mail-") else "payload")
for path in sorted((out / "optimization").glob("payload-*.jsonl")):
    payload(path, "payload-journal-repeat")
for path in sorted((out / "optimization").glob("mail-*.jsonl")):
    payload(path, "optimization-mail")
for path in sorted((out / "checkpoint").glob("mail-*.jsonl")):
    payload(path, "checkpoint-mail")

path = out / "optimization/queries-membership.jsonl"
if path.exists():
    for row in jsonl(path):
        add("optimization", "journal", "JIT", row["Rows"], "", row["Phase"], path.relative_to(out).as_posix(),
            ms=row["Ms"], allocated_bytes=row["AllocatedBytes"], candidates=row["CandidateRows"],
            journal_bytes=row["JournalBytes"])

for path in sorted((out / "checkpoint").glob("[0-9]*.jsonl")):
    for row in jsonl(path):
        name = path.relative_to(out).as_posix()
        add("checkpoint", "journal", "JIT", row["Rows"], row["Shape"], "checkpoint", name,
            ms=row["CheckpointMs"], writer_wait_ms=row["WriterPauseMs"], allocated_bytes=row["AllocatedBytes"],
            temp_bytes=row["TempBytes"], peak_disk_bytes=row["CombinedPeakDiskBytes"],
            peak_working_set=row["PeakWorkingSet"], sampled_peak_managed=row["SampledPeakManagedBytes"])
        if row["Before"]["Checksum"] != row["After"]["Checksum"]:
            raise ValueError(f"Inconsistent before and after checkpoint digests in {path}")
        for side in ("Before", "After"):
            state = row[side]
            add("checkpoint", "journal", "JIT", row["Rows"], row["Shape"], side.lower(), name,
                reopen_ms=state["OpenMs"], replay_ms=state["ReplayMs"], snapshot_bytes=state["SnapshotBytes"],
                journal_bytes=state["JournalBytes"], allocated_bytes=state["AllocatedBytes"])

path = out / "standard/recovery.jsonl"
if path.exists():
    for row in jsonl(path):
        if row["Status"] in ("passed", "expected-rejection"):
            add("recovery", "journal", "JIT", 1000, "", row["Stage"], path.relative_to(out).as_posix(),
                reopen_ms=row["ReopenMilliseconds"], repeat_ms=row["RepeatMilliseconds"],
                replay_ms=row["ReplayMilliseconds"], repair_bytes=row["RepairedBytes"],
                recovered_sequence=(2 if row["Committed"] else 1) if row["Committed"] is not None else None)

for path in [out / "standard/native-c.jsonl", out / "native-c-variant-a.jsonl"]:
    if path.exists():
        for row in jsonl(path):
            for key in ("create", "insert", "point", "indexed", "update", "delete", "reopen"):
                add("native", "sqlite-delete", "native C", 1000, row["variant"], key, path.relative_to(out).as_posix(),
                    ms=row[key+"_ms"], footprint_bytes=row["file_bytes"], sqlite_heap_bytes=row["sqlite_heap"],
                    peak_working_set=row["peak_ws"])

fields = ("suite", "engine", "runtime", "rows", "shape", "operation", "metric")
stats = {key: summary([value for value, _ in vals]) for key, vals in metrics.items()}
with (out / "statistics.csv").open("w", newline="", encoding="utf-8") as file:
    writer = csv.DictWriter(file, fieldnames=[*fields, "n", "median", "p95", "mad", "min", "max", "sources"])
    writer.writeheader()
    for key, row in sorted(stats.items()):
        writer.writerow(dict(zip(fields, key), **row, sources="|".join(sorted({src for _, src in metrics[key]}))))

charts = out / "figures"
charts.mkdir(exist_ok=True)
standard = []
for row in original["rows"](out / "standard"):
    key = ("standard", row["Engine"], row["Runtime"], row["Rows"], "", row["Operation"], "ms")
    if key in stats:
        if row["MedianMs"] != stats[key]["median"]:
            raise ValueError("Existing scaling figure diverges from raw standard statistics")
        for existing, normalized in (("OperationsPerSecond", "operations_s"), ("AllocatedBytes", "allocated_bytes"),
                                     ("PeakWorkingSet", "peak_working_set"), ("GrowthBytes", "file_growth_bytes")):
            metric_key = (*key[:-1], normalized)
            if metric_key in stats and not math.isclose(stats[metric_key]["median"], row[existing], rel_tol=1e-12):
                raise ValueError(f"Existing chart value differs for {metric_key}")
        standard.append(row)
original["chart"](standard, charts / "core-scaling.svg")
with (out / "core-scaling-input.csv").open("w", encoding="utf-8", newline="") as file:
    columns = ("Profile", "Engine", "Runtime", "Operation", "Rows", "Trials",
               "MedianMs", "OperationsPerSecond", "AllocatedBytes", "PeakWorkingSet", "GrowthBytes")
    writer = csv.DictWriter(file, fieldnames=columns, extrasaction="ignore")
    writer.writeheader()
    writer.writerows(standard)
point_rows = []


def panels(filename, title, specs):
    width = 1120
    height = 68 + 265 * math.ceil(len(specs)/2)
    svg = [f'<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}" role="img">',
           f'<title>{html.escape(title)}</title><rect width="100%" height="100%" fill="white"/>',
           '<g fill="#203044" font-family="system-ui,sans-serif">',
           f'<text x="34" y="33" font-size="22" font-weight="600">{html.escape(title)}</text>']
    colors = ("#26765d", "#295b95", "#8f4735", "#735396")
    for i, (caption, labels, curves) in enumerate(specs):
        x, y = 76 + 550*(i%2), 104 + 265*(i//2)
        svg.append(f'<text x="{x}" y="{y-27}" font-size="15" font-weight="600">{html.escape(caption)}</text>')
        limit = max((stats[k]["median"] for _, keys in curves for k in keys if k in stats), default=1)
        limit = max(limit, 1e-10)
        for j in range(5):
            ty = y + 145 - j*145/4
            svg.append(f'<path d="M{x},{ty:.2f}h420" stroke="#e0e6ea"/><text x="{x-9}" y="{ty+4:.2f}" text-anchor="end" font-size="11">{limit*j/4:.3g}</text>')
        for j, label in enumerate(labels):
            tx = x + j*420/max(1, len(labels)-1)
            svg.append(f'<text x="{tx:.1f}" y="{y+165}" text-anchor="middle" font-size="10">{html.escape(label)}</text>')
        for j, (name, keys) in enumerate(curves):
            color = colors[j]
            points = []
            for k, key in enumerate(keys):
                if key not in stats:
                    continue
                vals = stats[key]
                px = x + k*420/max(1, len(labels)-1)
                py = y + 145 - 145*vals["median"]/limit
                points.append((px,py))
                label = f"{name}, {labels[k]}: {vals['median']:.8g} (n={vals['n']})"
                svg.append(f'<circle cx="{px:.2f}" cy="{py:.2f}" r="4" fill="{color}" data-value="{vals["median"]}"><title>{html.escape(label)}</title></circle>')
                point_rows.append({"figure":filename, "panel":caption, "series":name, "x":labels[k],
                                   **dict(zip(fields, key)), "median":vals["median"], "n":vals["n"]})
            if points:
                coords = " ".join(f"{px:.2f},{py:.2f}" for px,py in points)
                svg.append(f'<polyline points="{coords}" fill="none" stroke="{color}" stroke-width="2"/>')
            lx = x + (j%2)*210
            ly = y + 188 + (j//2)*18
            svg.append(f'<circle cx="{lx}" cy="{ly-4}" r="4" fill="{color}"/><text x="{lx+10}" y="{ly}" font-size="11">{html.escape(name)}</text>')
    svg.append("</g></svg>")
    (charts / filename).write_text("\n".join(svg), encoding="utf-8")


matrix_sizes = (1000, 10000, 100000)
size_labels = [f"{n:,}" for n in matrix_sizes]
def matrix_keys(engine, mode, operation, metric):
    return [("standard", engine, mode, n, "", operation, metric) for n in matrix_sizes]

panels("runtime-and-providers.svg", "Release runtime and provider comparisons", [
    ("Prepared logical-ID lookup (ms)", size_labels,
     [(engine, matrix_keys(engine, "JIT", "indexed_id_prepared", "ms")) for engine in ("journal", "snapshot", "sqlite-delete", "sqlite-wal")]),
    ("Indexed range (ms)", size_labels,
     [(engine, matrix_keys(engine, "JIT", "secondary_range", "ms")) for engine in ("journal", "snapshot", "sqlite-delete", "sqlite-wal")]),
    ("Broiler journal scan, JIT vs NativeAOT (ms)", size_labels,
     [(mode, matrix_keys("journal", mode, "select_all", "ms")) for mode in ("JIT", "AOT")]),
    ("Broiler journal insert batch, JIT vs NativeAOT (rows/s)", size_labels,
     [(mode, matrix_keys("journal", mode, "insert_100", "operations_s")) for mode in ("JIT", "AOT")]),
])

full_sizes = (100, 1000, 10000, 100000, 1000000)
full_labels = [f"{n:,}" for n in full_sizes]
def full_keys(operation, metric):
    return [("full", "journal", "JIT", n, "", operation, metric) for n in full_sizes]

panels("journal-size-ladder.svg", "Journal JIT scaling through one million rows", [
    ("Prepared ID lookup (ms)", full_labels, [("prepared lookup", full_keys("indexed_id_prepared", "ms"))]),
    ("Scan plus materialization (ms)", full_labels, [("full-width scan", full_keys("select_all", "ms")),
                                                    ("projected scan", full_keys("projection_scan", "ms"))]),
    ("Single membership change managed allocation (bytes)", full_labels,
     [(op, full_keys(op+"_1", "allocated_bytes")) for op in ("insert", "delete")]),
    ("Single-row update latency and explicit commit (ms)", full_labels,
     [(label, full_keys("update_1", metric)) for label,metric in (("total", "ms"), ("commit", "commit_ms"))]),
])

checkpoint_sizes = (1000, 10000, 100000, 1000000)
checkpoint_labels = [f"{n:,}" for n in checkpoint_sizes]
def cp_keys(operation, metric):
    return [("checkpoint", "journal", "JIT", n, "small", operation, metric) for n in checkpoint_sizes]

recovery = [("BeforeAppend", "Before append"), ("PartialPayloadWritten", "Partial payload"),
            ("PartialCommitMarkerWritten", "Partial marker"), ("BeforeFlush", "Before flush"),
            ("BeforePublish", "Before publish"), ("AfterPublication", "After publish")]
panels("checkpoint-and-recovery.svg", "Checkpoint cost and recovery", [
    ("Journal suffix before and after checkpoint (bytes)", checkpoint_labels,
     [(phase, cp_keys(phase, "journal_bytes")) for phase in ("before", "after")]),
    ("Checkpoint duration and observed writer wait (ms)", checkpoint_labels,
     [(name, cp_keys("checkpoint", metric)) for name, metric in (("duration", "ms"), ("writer wait", "writer_wait_ms"))]),
    ("Reopen and replay on matched fixtures (ms)", checkpoint_labels,
     [(f"{metric[:-3]} {phase}", cp_keys(phase, metric)) for metric in ("reopen_ms", "replay_ms") for phase in ("before", "after")]),
    ("Reopen after journal child-process termination (ms)", [label for _,label in recovery],
     [(metric[:-3], [("recovery","journal","JIT",1000,"",stage,metric) for stage,_ in recovery])
      for metric in ("reopen_ms", "repeat_ms", "replay_ms")]),
])

with (out / "chart-data.csv").open("w", encoding="utf-8", newline="") as file:
    writer = csv.DictWriter(file, fieldnames=["figure", "panel", "series", "x", *fields, "median", "n"])
    writer.writeheader()
    writer.writerows(point_rows)
for file in charts.glob("*.svg"):
    tree = ET.parse(file)
    observed = [float(node.attrib["data-value"]) for node in tree.iter() if "data-value" in node.attrib]
    expected = [row["median"] for row in point_rows if row["figure"] == file.name]
    if observed != expected:
        raise ValueError(f"Figure values did not match statistical rows for {file.name}")

def hash_files(paths):
    digest = hashlib.sha256()
    for path in sorted(paths):
        digest.update(path.relative_to(root).as_posix().encode()+b"\0"+path.read_bytes()+b"\0")
    return digest.hexdigest()

runner_sources = [path for p in (data/"eng", data/"tests", mail/"eng", mail/"tests") for path in p.rglob("*")
                  if path.is_file() and path.suffix in {".cs",".py",".ps1",".csproj",".c",".def",".props",".targets"}
                  and not {"bin","obj","__pycache__"} & set(path.relative_to(p).parts)]
history = [p for p in old.rglob("*") if p.is_file() and not p.relative_to(old).parts[0].startswith("final-")]
verification = {
    "source_unchanged": all(identity["source_identity"](root/name) == baseline["source"][name]
                            for name in ("Broiler.Data", "Broiler.Mail")),
    "runner_and_test_sources_unchanged": hash_files(runner_sources) == baseline["benchmark_and_test_sha256"],
    "historical_artifacts_unchanged": hash_files(history) == baseline["historical_artifacts_sha256"],
    "checked_cross_provider_query_shapes": len(cross_worker),
    "chart_points_verified": len(point_rows),
    "invalid_jsonl_lines": issues,
}
build = json.loads((out / "build-environment.json").read_text(encoding="utf-8-sig"))
verification["binaries_unchanged"] = all(hashlib.sha256(Path(path).read_bytes()).hexdigest() == digest
                                            for path,digest in build["binary_sha256"].items())
revisions = {}
for name, original_repo in baseline["repositories"].items():
    repo = root if name == root.name else root/name
    pointer = repo/".git"
    git_dir = (repo/pointer.read_text().split(":",1)[1].strip()).resolve() if pointer.is_file() else pointer
    if original_repo["head"]:
        actual = subprocess.check_output(["git", f"--git-dir={git_dir}", f"--work-tree={repo}",
                                          "-c", f"safe.directory={repo.as_posix()}", "rev-parse", "HEAD"],
                                         text=True, env=dict(os.environ, GIT_OPTIONAL_LOCKS="0")).strip()
        revisions[name] = actual
        if actual != original_repo["head"]:
            raise ValueError(f"{name} moved during the campaign")
verification["git_heads_verified"] = revisions
report_text = (data / "docs/FINAL_BENCHMARK_REPORT.md").read_text(encoding="utf-8")
report_points = [
    (("standard", "journal", "JIT", 100000, "", "update_1", "ms"), ".2f"),
    (("standard", "snapshot", "JIT", 100000, "", "update_1", "ms"), ".2f"),
    (("standard", "journal", "JIT", 100000, "", "reopen", "ms"), ".2f"),
    (("startup", "journal", "AOT", 1, "", "repeated_launch", "process_elapsed_ms"), ".2f"),
    (("optimization", "journal", "JIT", 100000, "", "insert_commit", "journal_bytes"), ",.0f"),
    (("optimization", "journal", "JIT", 100000, "", "delete_commit", "journal_bytes"), ",.0f"),
    (("checkpoint", "journal", "JIT", 1000000, "small", "before", "replay_ms"), ".2f"),
    (("checkpoint", "journal", "JIT", 1000000, "small", "after", "replay_ms"), ".2f"),
    (("checkpoint", "journal", "JIT", 1000000, "small", "after", "reopen_ms"), ".2f"),
    (("mail", "journal", "JIT", 100000, "", "import", "allocated_bytes"), ",.0f"),
    (("mail", "sqlite", "JIT", 100000, "", "import", "ms"), ".2f"),
]
checked_report = []
for key, formatting in report_points:
    value = format(stats[key]["median"], formatting)
    if value not in report_text:
        raise ValueError(f"Report value {value} missing for {key}")
    checked_report.append({"metric": list(key), "formatted_median": value})
verification["report_numeric_checks"] = checked_report
def ms_text(value):
    return format(value, ".4f" if abs(value) < .01 else ".2f")


checked_tables = []
def verify_table_row(label, values):
    expected = "| " + " | ".join([label, *values]) + " |"
    if expected not in report_text:
        raise ValueError(f"Report table row differs from the raw statistics: {expected}")
    checked_tables.append(label)


for op,label in (
    ("indexed_id_prepared","Prepared logical-ID lookup"), ("indexed_id_new_command","New-command logical-ID lookup"),
    ("secondary_range","Indexed range"), ("projection_scan","Projected scan"), ("select_all","Full-width scan"),
    ("sort_date","ORDER BY date"), ("sort_limit","ORDER BY with LIMIT"),
    ("limit_offset","ORDER BY with LIMIT and OFFSET"), ("reopen","Connection reopen"),
):
    verify_table_row(label, [ms_text(stats[("standard", engine, "JIT", 100000, "", op, "ms")]["median"])
                             for engine in ("journal", "snapshot", "sqlite-delete", "sqlite-wal")])

for op in ("insert_1", "insert_100", "insert_10000", "update_1", "delete_1", "rollback",
           "empty_transaction", "autocommit_update", "mixed_read_write"):
    key = ("standard", "journal", "JIT", 100000, "", op)
    elapsed = stats[(*key, "ms")]
    verify_table_row(op.replace("_", " "), [ms_text(elapsed["median"]), ms_text(elapsed["p95"]),
        ms_text(stats[(*key, "commit_ms")]["median"]), format(stats[(*key, "allocated_bytes")]["median"], ",.0f"),
        format(stats[(*key, "file_growth_bytes")]["median"], ",.0f")])

for rows in (100, 1000, 10000, 100000):
    group = [("mail", mode, "JIT", rows, "", "import") for mode in ("journal", "sqlite")]
    timing = [stats[(*key,"ms")] for key in group]
    verify_table_row(f"{rows:,}", [f"{value['median']:.2f} ± {value['mad']:.2f}" for value in timing] +
                     [format(stats[(*key,"allocated_bytes")]["median"], ",.0f") for key in group])
verification["report_table_rows_verified"] = len(checked_tables)
raw_status = {}
for file in out.rglob("*.jsonl"):
    rows = jsonl(file)
    observed = collections.Counter(row.get("Status", row.get("status", "observed")) for row in rows)
    raw_status[file.relative_to(out).as_posix()] = dict(observed)
for file in out.rglob("*.csv"):
    with file.open(encoding="utf-8-sig", newline="") as stream:
        list(csv.reader(stream, strict=True))
for file in out.rglob("*.json"):
    json.loads(file.read_text(encoding="utf-8-sig"))
campaign = json.loads((out / "campaign-runs.json").read_text(encoding="utf-8"))
if any(value["status"] == "active" for value in campaign.values()):
    raise ValueError("The benchmark campaign is still active")
subruns = {path.parent.name: json.loads(path.read_text(encoding="utf-8-sig"))
           for path in sorted(out.glob("*/manifest.json"))}
validation = {}
for name in ("unit", "integration", "mail-tests"):
    path = out / "validation" / (name + ".log")
    raw = path.read_text(encoding="utf-8-sig")
    counters = re.search(r"Total:\s*(\d+), Errors:\s*(\d+), Failed:\s*(\d+), Skipped:\s*(\d+), Not Run:\s*(\d+)", raw)
    if counters is None:
        raise ValueError(f"No test counters in {path}")
    total, errors, failed, skipped, not_run = map(int, counters.groups())
    validation[name] = {"log": path.relative_to(out).as_posix(), "passed": total-failed-skipped-not_run,
                        "errors": errors, "failed": failed, "skipped": skipped, "not_run": not_run}
for name, sentinel in (("aot-cold","COLD_OK"),("aot-checkpoint","CHECKPOINT_OK"),("aot-journal","Reopen & Query"),
                       ("aot-matrix-build","win-x64\\publish"),("native-build","Built native benchmark")):
    path = out / "validation" / (name + ".log")
    validation[name] = {"log": path.relative_to(out).as_posix(), "status": "passed" if sentinel in
                        path.read_text(encoding="utf-8-sig") else "unverified"}
legacy = {key: {"command": value["command"], "status": value["status"],
                "original_log": (out / f"{key}.log").read_text(encoding="utf-8", errors="replace")}
          for key,value in campaign.items() if key.startswith(("legacy-", "nativeaot-legacy-", "commit-"))}
(out / "legacy-logs.json").write_text(json.dumps(legacy, indent=2), encoding="utf-8")
artifacts = {path.relative_to(out).as_posix(): hashlib.sha256(path.read_bytes()).hexdigest()
             for path in sorted(out.rglob("*")) if path.is_file() and path.suffix in {".jsonl", ".csv", ".svg"}}
manifest = {"preflight": "baseline.json", "build": "build-environment.json",
            "validation": validation,
            "build_and_test_logs": [path.relative_to(out).as_posix() for path in sorted((out/"validation").glob("*.log"))],
            "reporting_script_sha256": {name: hashlib.sha256((out/name).read_bytes()).hexdigest()
                                        for name in ("run-campaign.py", "confirm-payload.py", "summarize-campaign.py")},
            "preflight_events": ["The initial coordinator exited before any benchmark because localized MSVC discovery was decoded with cp1252. Retried with vswhere's UTF-8 output."],
            "verification": verification, "runs": campaign, "worker_manifests": subruns,
            "raw_case_status_counts": raw_status, "statistical_rows": len(stats), "artifact_sha256": artifacts}
(out / "final-manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
print(json.dumps({key: value for key, value in verification.items()
                  if key not in ("git_heads_verified", "report_numeric_checks")}, indent=2))
if not all(verification[key] for key in ("source_unchanged", "runner_and_test_sources_unchanged",
                                        "historical_artifacts_unchanged", "binaries_unchanged")):
    sys.exit(1)
