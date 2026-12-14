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
CONTROL_PREFIX = "CFactory.PlainTextGate.Tests.GateControls."
CONTROLS = {"Passing_label_does_not_identify_failed_check", "Conflicting_failed_headers_are_not_an_identity",
            "Scope_and_budget_cover_nested_task_fields", "Duplicate_command_cannot_substitute_for_enrolled_second_command"}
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
    controls = set()
    for row in rows:
        name = row.get("testName", "")
        if name.startswith(CONTROL_PREFIX):
            control = name[len(CONTROL_PREFIX):]
            if control not in CONTROLS or control in controls or row.get("outcome") != "Passed":
                sys.exit(f"Invalid or failing gate control: {name}; gate not qualified.")
            controls.add(control)
            continue
        match = ROW.fullmatch(name)
        if not match or match.groups() in matrix or row.get("outcome") not in ("Passed", "Failed"):
            sys.exit(f"Unexpected, duplicate or unexecuted row: {row.attrib}; gate incomplete.")
        layout, path = match.groups()
        outcome = matrix[layout, path] = row.get("outcome")
        counts[path][outcome] += 1
        if outcome == "Failed":
            message = row.findtext("./{*}Output/{*}ErrorInfo/{*}Message", default="")
            reasons = {line.partition(":")[0] for line in message.splitlines()} & CATEGORIES
            counts[path].update(reasons or {"fixture/other"})

    if controls != CONTROLS:
        sys.exit(f"Missing gate controls: {sorted(CONTROLS - controls)}")
    print(f"gate controls: {len(controls)} passed")
    shared = {layout for layout, path in matrix if path == "automatic"}
    manual = {layout for layout, path in matrix if path == "manual-reopen"}
    manual_only = {"distinct-errors-at-capacity", "repeated-split-comparison"}
    if len(shared) != 12 or shared & manual_only or manual != shared | manual_only:
        sys.exit(f"Incomplete gate: expected 12 paired and two manual-only layouts, found {len(matrix)} rows.")
    for path, totals in counts.items():
        print(f"{path}: " + ", ".join(f"{key}={totals[key]}" for key in sorted(totals)))
    return int(result.returncode != 0 or any(v != "Passed" for v in matrix.values()))


if __name__ == "__main__":
    sys.exit(main())
