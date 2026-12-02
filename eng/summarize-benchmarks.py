"""Summarize durable benchmark samples and generate dependency-free SVG charts."""
import argparse
import csv
import html
import json
import math
from pathlib import Path
import statistics

COLORS = {"journal": "#26765d", "snapshot": "#8f4735", "sqlite-delete": "#295b95", "sqlite-wal": "#735396"}


def p95(values):
    return sorted(values)[math.ceil(len(values) * 0.95) - 1]


def rows(directory):
    observed_digests = {}
    for file in sorted(directory.glob("JIT-*.jsonl")) + sorted(directory.glob("AOT-*.jsonl")):
        for line in file.read_text(encoding="utf-8").splitlines():
            row = json.loads(line)
            sample = row.get("Samples")
            result = {k: row[k] for k in ("Profile", "Engine", "Runtime", "Operation", "Rows", "Operations", "Status", "Reason", "PeakWorkingSet")}
            result["Trials"] = len(sample or [])
            if row["Status"] == "passed" and sample:
                for trial in sample:
                    if trial.get("ResultRows") is not None:
                        key = (row["Profile"], row["Rows"], row["Operation"])
                        digest = (trial["ResultRows"], trial.get("Checksum"))
                        if observed_digests.setdefault(key, digest) != digest:
                            raise ValueError(f"{file}: cross-worker result mismatch in {key}")
                times = [value["Milliseconds"] for value in sample]
                median = statistics.median(times)
                result.update(MedianMs=median, P95Ms=p95(times),
                              MadMs=statistics.median(abs(time - median) for time in times),
                              ExecuteMs=statistics.median(value["ExecuteMilliseconds"] for value in sample),
                              CommitMs=statistics.median(value["CommitMilliseconds"] for value in sample),
                              AllocatedBytes=statistics.median(value["AllocatedBytes"] for value in sample),
                              FootprintBytes=statistics.median(value["FootprintBytes"] for value in sample),
                              GrowthBytes=statistics.median(value["FileGrowthBytes"] for value in sample),
                              OperationsPerSecond=1000 * row["Operations"] / median if median else None)
                if result["Operation"] in {"empty_transaction", "rollback", "autocommit_update", "mixed_read_write"} or result["Operation"].split("_")[0] in {"insert", "update", "delete"}:
                    result["TransactionsPerSecond"] = 1000 / median if median else None
                    if result["Operation"] in {"empty_transaction", "rollback"}:
                        result["LogicalCommitBytes"] = 0 if row["Engine"] in {"journal", "snapshot"} else None
                    elif row["Engine"] == "journal":
                        result["LogicalCommitBytes"] = result["GrowthBytes"]
                    elif row["Engine"] == "snapshot":
                        result["LogicalCommitBytes"] = result["FootprintBytes"]
            yield result


def chart(data, path):
    specs = [("Update latency (ms)", "update_1", "MedianMs"),
             ("Batch insert (rows/s)", "insert_100", "OperationsPerSecond"),
             ("Update allocations (bytes)", "update_1", "AllocatedBytes"),
             ("Process peak RSS through reopen (MiB)", "reopen", "PeakWorkingSet"),
             ("Insert file growth (bytes)", "insert_1", "GrowthBytes"),
             ("Full-width scan latency (ms)", "select_all", "MedianMs")]
    data = [row for row in data if row["Runtime"] == "JIT" and row["Status"] == "passed" and row["Trials"] >= 7]
    output = ['<svg xmlns="http://www.w3.org/2000/svg" width="1000" height="800" viewBox="0 0 1000 800" role="img">',
              '<title>Broiler.Data STANDARD benchmark scaling</title>',
              '<rect width="100%" height="100%" fill="#fff"/>',
              '<g font-family="system-ui,sans-serif" fill="#243040">']
    for i, (engine, color) in enumerate(COLORS.items()):
        x = i * 240 + 32
        output.append(f'<circle cx="{x}" cy="30" r="5" fill="{color}"/><text x="{x + 12}" y="35" font-size="15">{engine}</text>')
    for i, (label, operation, metric) in enumerate(specs):
        x, y = 72 + (i % 2) * 485, 94 + (i // 2) * 248
        matches = [row for row in data if row["Operation"] == operation and row.get(metric) is not None]
        if metric == "GrowthBytes":
            matches = [row for row in matches if row["Engine"] == "journal"]
        if not matches:
            continue
        def value(row):
            return row[metric] / 1048576 if metric == "PeakWorkingSet" else row[metric]
        maximum = max(1e-12, max(value(row) for row in matches))
        sizes = sorted({row["Rows"] for row in matches})
        output.append(f'<text x="{x}" y="{y - 14}" font-weight="600">{html.escape(label)}</text>')
        for tick in range(5):
            ty = y + 168 - tick * 42
            output.append(f'<path d="M{x},{ty}h368" stroke="#dce3e9"/><text x="{x - 6}" y="{ty + 4}" font-size="10" text-anchor="end">{maximum * tick / 4:.3g}</text>')
        for j, size in enumerate(sizes):
            tx = x + j * 368 / max(1, len(sizes) - 1)
            output.append(f'<text x="{tx}" y="{y + 186}" font-size="11" text-anchor="middle">{size:,}</text>')
        for engine, color in COLORS.items():
            samples = sorted((row for row in matches if row["Engine"] == engine), key=lambda row: row["Rows"])
            points = [(x + sizes.index(row["Rows"]) * 368 / max(1, len(sizes) - 1), y + 168 - 168 * value(row) / maximum)
                      for row in samples]
            if points:
                coords = " ".join(f"{px:.1f},{py:.1f}" for px, py in points)
                output.append(f'<polyline points="{coords}" fill="none" stroke="{color}" stroke-width="2"/>')
                output.extend(f'<circle cx="{px:.1f}" cy="{py:.1f}" r="3" fill="{color}"/>' for px, py in points)
    output.append('</g></svg>')
    path.write_text("\n".join(output), encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("--chart", type=Path)
    args = parser.parse_args()
    data = list(rows(args.run))
    fields = list(dict.fromkeys(key for row in data for key in row))
    with (args.run / "summary.csv").open("w", newline="", encoding="utf-8") as file:
        writer = csv.DictWriter(file, fieldnames=fields)
        writer.writeheader()
        writer.writerows(data)
    if args.chart:
        chart(data, args.chart)


if __name__ == "__main__":
    main()
