"""Run the entire plain-text release matrix; a missing/skipped path is never a pass."""
import argparse
from collections import Counter
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

PROJECT = Path(__file__).with_name("CFactory.PlainTextGate.Tests.csproj").resolve()
ROW = re.compile(r'^CFactory\.PlainTextGate\.Tests\.PlainTextRepairGate\.Delivered_request'
                 r'\(layout: "([a-z-]+)", path: "(automatic|manual-reopen)"\)$')
CATEGORIES = {"delivery", "identity", "attribution", "inclusion", "budget", "rerun", "allocation"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--trx", type=Path, help="save a copy of the test results")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="cf-plain-gate-") as temp:
        result = subprocess.run(["dotnet", "test", str(PROJECT), "--nologo", "-nodeReuse:false",
                                 "-p:UseSharedCompilation=false", "--results-directory", temp,
                                 "--logger", "trx;LogFileName=gate.trx"], cwd=PROJECT.parent)
        trx = Path(temp, "gate.trx")
        if not trx.is_file():
            sys.exit("No TRX produced; gate not evaluated.")
        if args.trx:
            shutil.copyfile(trx, args.trx)
        rows = ET.parse(trx).findall("./{*}Results/{*}UnitTestResult")

    matrix = {}
    counts = {p: Counter() for p in ("manual-reopen", "automatic")}
    for row in rows:
        match = ROW.fullmatch(row.get("testName", ""))
        if not match or match.groups() in matrix or row.get("outcome") not in ("Passed", "Failed"):
            sys.exit(f"Unexpected, duplicate or unexecuted row: {row.attrib}; gate incomplete.")
        layout, path = match.groups()
        outcome = matrix[layout, path] = row.get("outcome")
        counts[path][outcome] += 1
        if outcome == "Failed":
            message = row.findtext("./{*}Output/{*}ErrorInfo/{*}Message", default="")
            reasons = {line.partition(":")[0] for line in message.splitlines()} & CATEGORIES
            counts[path].update(reasons or {"fixture/other"})

    paths = [{layout for layout, p in matrix if p == path} for path in counts]
    if len(paths[0]) != 12 or paths[0] != paths[1]:
        sys.exit(f"Incomplete gate: expected the same 12 layouts on both paths, found {len(matrix)} rows.")
    for path, totals in counts.items():
        print(f"{path}: " + ", ".join(f"{key}={totals[key]}" for key in sorted(totals)))
    return int(result.returncode != 0 or any(v != "Passed" for v in matrix.values()))


if __name__ == "__main__":
    sys.exit(main())
