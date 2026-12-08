#!/usr/bin/env python3
"""Summarise a Cobertura report for FS.EntityFramework.Library and enforce coverage gates.

Usage:
  coverage_report.py <coverage.cobertura.xml> [--files]
      [--min-line 90] [--min-branch 85]
      [--diff-base origin/main --min-diff-line 90]
      [--summary $GITHUB_STEP_SUMMARY]

Gates:
  --min-line / --min-branch   whole-project floor for all packages under src/.
  --diff-base / --min-diff-line
      "patch coverage": share of coverable lines changed since the merge base with --diff-base that are covered.
      Only lines the coverage tool considers executable count; comments, blank lines and deleted lines do not.
"""
import argparse
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict

SOURCE_ROOT = "src/"


def load_report(path: str) -> dict[str, dict[int, list[int]]]:
    """Returns repo-relative file -> line -> [hits, covered branches, total branches]."""
    root = ET.parse(path).getroot()
    files: dict[str, dict[int, list[int]]] = defaultdict(dict)
    for cls in root.iter("class"):
        name = cls.get("filename", "").replace("\\", "/")
        if SOURCE_ROOT not in name or "/obj/" in name:
            continue
        rel = SOURCE_ROOT + name.split(SOURCE_ROOT, 1)[1]
        for line in cls.iter("line"):
            number = int(line.get("number"))
            hits = int(line.get("hits"))
            covered = total = 0
            if line.get("branch") == "True":
                cond = line.get("condition-coverage", "")  # e.g. "50% (1/2)"
                if "(" in cond:
                    covered, total = map(int, cond.split("(")[1].rstrip(")").split("/"))
            # A source line can appear in several classes (e.g. async state machines): keep the best result.
            entry = files[rel].setdefault(number, [0, 0, 0])
            entry[0] = max(entry[0], hits)
            entry[1] = max(entry[1], covered)
            entry[2] = max(entry[2], total)
    return files


def changed_lines(base: str) -> dict[str, set[int]]:
    """Lines added or modified since the merge base with `base`, for C# files under src/."""
    diff = subprocess.run(
        ["git", "diff", "--unified=0", "--no-color", f"{base}...HEAD", "--", f"{SOURCE_ROOT}*.cs"],
        check=True, capture_output=True, text=True).stdout
    result: dict[str, set[int]] = defaultdict(set)
    current = None
    for line in diff.splitlines():
        if line.startswith("+++ "):
            path = line[4:]
            current = path[2:] if path.startswith("b/") else None
        elif line.startswith("@@") and current:
            match = re.search(r"\+(\d+)(?:,(\d+))?", line)
            start, count = int(match.group(1)), int(match.group(2) or 1)
            result[current].update(range(start, start + count))
    return result


def pct(covered: int, total: int) -> float:
    return 100 * covered / total if total else 100.0


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("report")
    parser.add_argument("--files", action="store_true", help="print per-file coverage, worst first")
    parser.add_argument("--min-line", type=float, default=0)
    parser.add_argument("--min-branch", type=float, default=0)
    parser.add_argument("--diff-base", help="git ref to compute patch coverage against (e.g. origin/main)")
    parser.add_argument("--min-diff-line", type=float, default=0)
    parser.add_argument("--summary", help="append a Markdown summary to this file (e.g. $GITHUB_STEP_SUMMARY)")
    args = parser.parse_args()

    files = load_report(args.report)

    rows = []
    for name, lines in files.items():
        rows.append((name,
                     sum(1 for e in lines.values() if e[0] > 0), len(lines),
                     sum(e[1] for e in lines.values()), sum(e[2] for e in lines.values())))
    lc, lt = sum(r[1] for r in rows), sum(r[2] for r in rows)
    bc, bt = sum(r[3] for r in rows), sum(r[4] for r in rows)
    line_pct, branch_pct = pct(lc, lt), pct(bc, bt)

    if args.files:
        for name, flc, flt, fbc, fbt in sorted(rows, key=lambda r: pct(r[1], r[2])):
            print(f"{pct(flc, flt):6.1f}% line ({flc}/{flt})  {pct(fbc, fbt):6.1f}% branch ({fbc}/{fbt})  "
                  f"{name[len(SOURCE_ROOT):]}")
    print(f"TOTAL line {line_pct:.2f}% ({lc}/{lt})  branch {branch_pct:.2f}% ({bc}/{bt})")

    failures = []
    if lt == 0:
        failures.append("coverage report contains no src/ lines")
    # Every package directory under src/ must appear in the report, or an untested package would be invisible.
    if os.path.isdir(SOURCE_ROOT):
        for package in sorted(d for d in os.listdir(SOURCE_ROOT) if os.path.isdir(SOURCE_ROOT + d)):
            if not any(name.startswith(f"{SOURCE_ROOT}{package}/") for name in files):
                print(f"MISSING from report: {SOURCE_ROOT}{package}/ (0% coverage)", file=sys.stderr)
                failures.append(f"package {package} has no entry in the coverage report")
    if line_pct < args.min_line:
        failures.append(f"line coverage {line_pct:.2f}% < {args.min_line}%")
    if branch_pct < args.min_branch:
        failures.append(f"branch coverage {branch_pct:.2f}% < {args.min_branch}%")

    diff_text = None
    uncovered_changes: list[str] = []
    if args.diff_base:
        changed = changed_lines(args.diff_base)
        dc = dt = 0
        for name, numbers in changed.items():
            coverable = files.get(name, {})
            for number in sorted(numbers):
                if number in coverable:
                    dt += 1
                    if coverable[number][0] > 0:
                        dc += 1
                    else:
                        uncovered_changes.append(f"{name}:{number}")
        diff_pct = pct(dc, dt)
        diff_text = f"{diff_pct:.2f}% ({dc}/{dt} changed coverable lines)" if dt else "n/a (no changed coverable lines)"
        print(f"PATCH line {diff_text} vs {args.diff_base}")
        for location in uncovered_changes[:50]:
            print(f"  uncovered: {location}")
        if dt and diff_pct < args.min_diff_line:
            failures.append(f"patch coverage {diff_pct:.2f}% < {args.min_diff_line}%")

    if args.summary:
        with open(args.summary, "a", encoding="utf-8") as out:
            out.write("### Coverage\n\n| Metric | Value | Gate |\n|---|---|---|\n")
            out.write(f"| Line | {line_pct:.2f}% ({lc}/{lt}) | ≥ {args.min_line:g}% |\n")
            out.write(f"| Branch | {branch_pct:.2f}% ({bc}/{bt}) | ≥ {args.min_branch:g}% |\n")
            if diff_text is not None:
                out.write(f"| Patch (changed lines) | {diff_text} | ≥ {args.min_diff_line:g}% |\n")
            if uncovered_changes:
                out.write("\n<details><summary>Uncovered changed lines</summary>\n\n")
                out.write("\n".join(f"- `{loc}`" for loc in uncovered_changes[:200]) + "\n\n</details>\n")
            out.write("\n" + ("**Failed:** " + "; ".join(failures) if failures else "All coverage gates passed.") + "\n")

    for failure in failures:
        print(f"Coverage gate failed: {failure}", file=sys.stderr)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
