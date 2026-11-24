#!/usr/bin/env python3
"""Replay real commits with a planted bug and compare CT's selection against a full native run.

For each commit C (oldest first) the clone is reset to C^, CT is brought back to a fresh verdict,
then C plus one planted bug in C's changed source lines is applied. A full native run is the ground
truth: tests that fail with the bug but not without it are the tests CT must select. CT's selection
is what the live daemon executed after the index moved to the bugged tree.

The clone must already be registered, CT-enabled, and served by a running CT daemon.
"""

from __future__ import annotations

import argparse
import os
import json
import random
import re
import sqlite3
import sys
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path

PY_MUTATIONS = [
    (r"==", "!="), (r"!=", "=="), (r"\bis not\b", "is"), (r"\bis\b(?! not)", "is not"),
    (r"\bnot\s+", ""), (r"\bTrue\b", "False"), (r"\bFalse\b", "True"), (r"\band\b", "or"),
    (r"\bor\b", "and"), (r"<=", ">"), (r"(?<![-=<>])>=", "<"), (r"(?<![-=<>])>(?![=>])", "<="),
    (r"(?<![<])<(?![=<])", ">="), (r"\+ 1\b", "- 1"), (r"- 1\b", "+ 1"),
    (r"\breturn\s+(?!None\b)\S.*$", "return None"),
]
CS_MUTATIONS = [
    (r"==", "!="), (r"!=", "=="), (r"&&", "||"), (r"\|\|", "&&"), (r"\btrue\b", "false"),
    (r"\bfalse\b", "true"), (r"!(?=[A-Za-z_(])", ""), (r"<=", ">"), (r"(?<![=<>])>=", "<"),
    (r"\+ 1\b", "- 1"), (r"- 1\b", "+ 1"),
]
PY_SKIP = re.compile(r"^\s*(#|import |from |@|def |class |async def |\"|')")
CS_SKIP = re.compile(r"^\s*(//|using |\[|namespace |#)")


def sh(args: list[str], cwd: Path, check: bool = True, timeout: int | None = None) -> subprocess.CompletedProcess:
    process = subprocess.run(args, cwd=cwd, text=True, capture_output=True, timeout=timeout)
    if check and process.returncode != 0:
        raise RuntimeError(f"{' '.join(args)} failed: {process.stdout[-2000:]}{process.stderr[-2000:]}")
    return process


def outside_strings(line: str, index: int) -> bool:
    return line[:index].count('"') % 2 == 0 and line[:index].count("'") % 2 == 0


class Python:
    sources = re.compile(r"^src/.*\.py$")
    mutations, skip = PY_MUTATIONS, PY_SKIP

    def __init__(self, root: Path):
        self.root = root

    def full_run(self, out: Path) -> tuple[dict[str, str], float, dict[str, str]]:
        report = out / "junit.xml"
        python = ["uv", "run", "--frozen", "python"] if (self.root / "uv.lock").exists() else [str(self.root / ".venv/bin/python")]
        started = time.monotonic()
        sh(python + ["-m", "pytest", "-q", "-p", "no:cacheprovider", f"--junitxml={report}"],
           self.root, check=False, timeout=1800)
        elapsed = time.monotonic() - started
        outcomes, cases = {}, {}
        if report.exists():
            for case in ET.parse(report).iter("testcase"):
                module = case.get("classname") or case.get("name", "")
                key = f"{module}::{case.get('name')}"
                tags = {child.tag for child in case}
                outcomes[key] = "failed" if tags & {"failure", "error"} else "skipped" if "skipped" in tags else "passed"
                cases[key] = self.case_id(module)
        return outcomes, elapsed, cases

    @staticmethod
    def hint_case(test: dict, suite: set[str]) -> str | None:
        return "py-test:" + test["file"] if test.get("file") else None

    def case_id(self, dotted: str) -> str:
        parts = dotted.split(".")
        for end in range(len(parts), 0, -1):
            candidate = "/".join(parts[:end]) + ".py"
            if (self.root / candidate).exists():
                return "py-test:" + candidate
        return "py-test:?" + dotted


class Dotnet:
    sources = re.compile(r"^src/.*\.cs$")
    mutations, skip = CS_MUTATIONS, CS_SKIP
    project = "tests/Miller.Tests/Miller.Tests.csproj"

    @staticmethod
    def hint_case(test: dict, suite: set[str]) -> str | None:
        name = test.get("name")
        return next((case for case in suite if case.endswith("." + name) or f".{name}(" in case), None)

    def __init__(self, root: Path):
        self.root = root

    def full_run(self, out: Path) -> tuple[dict[str, str], float, dict[str, str]]:
        started = time.monotonic()
        process = sh(["dotnet", "test", self.project, "-c", "Release", "--filter", "Category!=Scale",
                      "--logger", "trx;LogFileName=gt.trx", "--results-directory", str(out)],
                     self.root, check=False, timeout=7200)
        elapsed = time.monotonic() - started
        outcomes, cases = {}, {}
        trx = out / "gt.trx"
        if not trx.exists():
            raise BuildBroken(process.stdout[-1500:])
        ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
        for result in ET.parse(trx).iterfind(".//t:UnitTestResult", ns):
            key = result.get("testName")
            status = result.get("outcome")
            outcomes[key] = "failed" if status == "Failed" else "passed" if status == "Passed" else "skipped"
            cases[key] = "xunit:" + key
        return outcomes, elapsed, cases


class BuildBroken(Exception):
    pass


def changed_lines(root: Path, commit: str, sources: re.Pattern) -> tuple[list[tuple[str, int]], list[tuple[str, int]]]:
    """Added source lines in `commit`, plus one anchor per hunk so pure deletions still have a position."""
    diff = sh(["git", "diff", "-U0", f"{commit}^", commit], root).stdout
    lines, anchors, path, number = [], [], None, 0
    for row in diff.splitlines():
        if row.startswith("+++ "):
            path = row[6:] if row.startswith("+++ b/") and sources.match(row[6:]) else None
        elif row.startswith("@@") and path:
            number = int(re.match(r"@@ -\S+ \+(\d+)", row).group(1))
            anchors.append((path, max(number, 1)))
        elif row.startswith("+") and path:
            lines.append((path, number))
            number += 1
    return lines, anchors


def mutants(root: Path, commit: str, lang) -> list[tuple[str, int, str, str]]:
    added, anchors = changed_lines(root, commit, lang.sources)
    near = {(path, n + offset) for path, n in added + anchors for offset in range(-15, 16)} - set(added)
    found = []
    for pool in (added, sorted(near)):
        candidates = []
        for path, number in pool:
            text = (root / path).read_text(encoding="utf-8").splitlines()
            if not 1 <= number <= len(text) or lang.skip.match(text[number - 1]):
                continue
            line = text[number - 1]
            for pattern, replacement in lang.mutations:
                match = next((m for m in re.finditer(pattern, line) if outside_strings(line, m.start())), None)
                if match:
                    mutated = line[:match.start()] + re.sub(pattern, replacement, match.group(0)) + line[match.end():]
                    if mutated != line:
                        candidates.append((path, number, pattern, mutated))
        random.Random(commit).shuffle(candidates)
        found += candidates
    return found


def apply_mutant(root: Path, path: str, number: int, mutated: str) -> None:
    file = root / path
    lines = file.read_text(encoding="utf-8").split("\n")
    lines[number - 1] = mutated
    file.write_text("\n".join(lines), encoding="utf-8")


class Ct:
    def __init__(self, miller: str, root: Path):
        self.miller, self.root = miller, root
        self.db = root / ".miller/ct.db"

    def status(self) -> dict:
        return json.loads(sh([self.miller, "tests", "status", "--json", "--workspace", str(self.root)], self.root).stdout)

    def refresh(self) -> None:
        sh([self.miller, "refresh", "--wait", "--workspace", str(self.root)], self.root, timeout=1800)

    def explicit_run(self) -> None:
        sh([self.miller, "tests", "run", "--wait", "--workspace", str(self.root)], self.root, check=False, timeout=7200)

    def settle(self, since: str, quiet: float = 5.0, limit: float = 1800.0) -> None:
        """Return once the daemon has been idle with no run for `quiet` seconds after any run since `since`."""
        started, idle_since = time.monotonic(), None
        while time.monotonic() - started < limit:
            daemon = self.status()["daemon"]
            busy = daemon.get("activity") != "idle" or daemon.get("run") is not None
            idle_since = None if busy else idle_since or time.monotonic()
            if idle_since and time.monotonic() - idle_since >= quiet and self.runs_open(since) == 0:
                return
            time.sleep(0.5)
        raise TimeoutError("CT daemon did not settle")

    def log_mark(self) -> tuple[Path, int]:
        logs = sorted((self.root / ".miller/logs").glob("miller-*.log"))
        return (logs[-1], logs[-1].stat().st_size) if logs else (None, 0)

    def selection_outcomes(self, mark: tuple[Path, int]) -> list[str]:
        """The daemon's `ct enqueue` verdicts logged since `mark`: `selected=N` or `outcome=X`."""
        path, offset = mark
        logs = sorted((self.root / ".miller/logs").glob("miller-*.log"))
        text = "".join(log.read_text(errors="replace")[offset if log == path else 0:]
                       for log in logs if path is None or log >= path)
        return re.findall(r"CtDaemon: ct enqueue (?:no-run )?.*?\b((?:selected|outcome)=\S+)", text)

    def impact_hint(self, paths: list[str]) -> list[dict]:
        if not paths:
            return []
        process = sh([self.miller, "impact", "--changed-paths", ",".join(paths), "--json", "--workspace", str(self.root)],
                     self.root, check=False)
        try:
            return json.loads(process.stdout).get("tests", [])
        except json.JSONDecodeError:
            return []

    def query(self, sql: str, args: tuple) -> list[tuple]:
        with sqlite3.connect(f"file:{self.db}?mode=ro", uri=True) as connection:
            return connection.execute(sql, args).fetchall()

    def runs_open(self, since: str) -> int:
        return self.query("select count(*) from test_runs where started_at >= ? and ended_at is null", (since,))[0][0]

    def runs_since(self, since: str) -> tuple[set[str], dict[str, str], str | None, float]:
        runs = self.query("select id, ended_at, started_at from test_runs where started_at >= ?", (since,))
        results = self.query(
            "select r.test_case_id, r.status from test_results r join test_runs t on t.id = r.test_run_id "
            "where t.started_at >= ?", (since,))
        ended = max((row[1] for row in runs if row[1]), default=None)
        executing = sum(parse(row[1]) - parse(row[2]) for row in runs if row[1] and row[2])
        return {row[0] for row in results}, dict(results), ended, executing


def parse(stamp: str) -> float:
    return datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", stamp)).timestamp()


def now_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="microseconds").replace("+00:00", "0+00:00")


def replay(args) -> None:
    os.environ["PYTHONDONTWRITEBYTECODE"] = "1"
    root = Path(args.repo).resolve()
    lang = (Python if args.lang == "python" else Dotnet)(root)
    ct = Ct(args.miller, root)
    commits = sh(["git", "log", "--no-merges", "--format=%H", f"-n{args.commits}", args.head, "--", *args.paths],
                 root).stdout.split()[::-1]
    done = set()
    out_file = Path(args.out)
    if out_file.exists():
        done = {json.loads(row)["commit"] for row in out_file.read_text().splitlines() if row.strip()}
    for commit in commits:
        if commit in done:
            continue
        record = run_commit(root, lang, ct, commit, args.tries, args.selection_only)
        with out_file.open("a") as handle:
            handle.write(json.dumps(record) + "\n")
        print(json.dumps({k: record.get(k) for k in ("commit", "outcome", "missed_cases", "selected_count", "suite_cases",
                                                  "full_seconds", "ct_verdict_seconds")}), flush=True)


def selection_probe(root: Path, lang, ct: Ct, commit: str) -> dict:
    """CT's selection decision for C plus its first planted bug, with no ground-truth run."""
    sh(["git", "checkout", "-q", "-f", commit], root)
    candidates = mutants(root, commit, lang)
    if not candidates:
        return {"outcome": "no-mutant"}
    path, number, pattern, mutated = candidates[0]
    apply_mutant(root, path, number, mutated)
    since, mark = now_iso(), ct.log_mark()
    ct.refresh()
    ct.settle(since)
    selected, _, ended, _ = ct.runs_since(since)
    changed = sh(["git", "diff", "--name-only", f"{commit}^", commit], root).stdout.split()
    return {
        "outcome": "selection-only",
        "mutant": {"path": path, "line": number, "operator": pattern, "mutated": mutated.strip()},
        "ct_selection": ct.selection_outcomes(mark),
        "selected_count": len(selected),
        "hint_tests": len(ct.impact_hint(changed)),
        "ct_verdict_seconds": round(parse(ended) - parse(since), 2) if ended else None,
    }


def run_commit(root: Path, lang, ct: Ct, commit: str, tries: int, selection_only: bool = False) -> dict:
    record = {"commit": commit, "subject": sh(["git", "log", "-1", "--format=%s", commit], root).stdout.strip()}
    sh(["git", "checkout", "-q", "-f", f"{commit}^"], root)
    ct.refresh()
    ct.settle(now_iso())
    if selection_only:
        return {**record, **selection_probe(root, lang, ct, commit)}
    ct.explicit_run()
    ct.settle(now_iso())
    sh(["git", "checkout", "-q", "-f", commit], root)
    with tempfile.TemporaryDirectory() as scratch:
        try:
            clean, _, _ = lang.full_run(Path(scratch) / "clean")
        except BuildBroken:
            return {**record, "outcome": "commit-does-not-build"}
        clean_failed = {key for key, status in clean.items() if status == "failed"}
        attempts, new_failed, chosen = 0, set(), None
        for path, number, pattern, mutated in mutants(root, commit, lang)[:tries]:
            attempts += 1
            apply_mutant(root, path, number, mutated)
            try:
                outcomes, full_seconds, cases = lang.full_run(Path(scratch) / f"bug{attempts}")
            except BuildBroken:
                sh(["git", "checkout", "-q", "-f", commit], root)
                continue
            new_failed = {key for key, status in outcomes.items() if status == "failed"} - clean_failed
            chosen = {"path": path, "line": number, "operator": pattern, "mutated": mutated.strip()}
            if new_failed:
                break
            sh(["git", "checkout", "-q", "-f", commit], root)
        if chosen is None:
            return {**record, "outcome": "no-mutant", "attempts": attempts}
    since, mark = now_iso(), ct.log_mark()
    started = time.monotonic()
    ct.refresh()
    ct.settle(since)
    selected, ct_results, ended, executing = ct.runs_since(since)
    suite = set(cases.values())
    failing_cases = {cases[key] for key in new_failed}
    missed = sorted(failing_cases - selected)
    changed = sh(["git", "diff", "--name-only", f"{commit}^", commit], root).stdout.split()
    hinted = {lang.hint_case(test, suite) for test in ct.impact_hint(changed)} - {None}
    tests_in_selected = sum(1 for case in cases.values() if case in selected)
    return {
        **record,
        "outcome": "detected" if new_failed else "undetected-by-suite",
        "mutant": chosen,
        "attempts": attempts,
        "new_failing_tests": sorted(new_failed),
        "failing_cases": sorted(failing_cases),
        "missed_cases": missed,
        "ct_red_on_failing": sorted(c for c in failing_cases if ct_results.get(c) == "failed"),
        "ct_selection": ct.selection_outcomes(mark),
        "selected_count": len(selected),
        "hint_count": len(hinted),
        "hint_missed_cases": sorted(failing_cases - hinted),
        "suite_cases": len(suite),
        "selected_tests": tests_in_selected,
        "suite_tests": len(cases),
        "full_seconds": round(full_seconds, 2),
        "ct_verdict_seconds": round(parse(ended) - parse(since), 2) if ended else None,
        "ct_execute_seconds": round(executing, 2),
        "wall_seconds": round(time.monotonic() - started, 2),
    }


def summarize(path: str) -> dict:
    """Score a results file against the gate: misses <= 1%, median selection <= 20%, verdict time <= 50%."""
    rows = [json.loads(row) for row in Path(path).read_text().splitlines() if row.strip()]
    for row in rows:
        if row["outcome"] in ("detected", "undetected-by-suite") and not row["suite_cases"]:
            row["outcome"] = "ground-truth-run-failed"
    measured = [row for row in rows if row["outcome"] in ("detected", "undetected-by-suite")]
    detected = [row for row in measured if row["outcome"] == "detected"]
    failing = sum(len(row["failing_cases"]) for row in detected)

    def median(values: list[float]) -> float | None:
        values = sorted(values)
        return None if not values else (values[len(values) // 2] + values[(len(values) - 1) // 2]) / 2

    ratios = [row["ct_verdict_seconds"] / row["full_seconds"] for row in measured if row["ct_verdict_seconds"]]
    return {
        "commits": len(rows),
        "measured": len(measured),
        "skipped": {o: sum(r["outcome"] == o for r in rows) for o in {r["outcome"] for r in rows} - {"detected", "undetected-by-suite"}},
        "detected_bugs": len(detected),
        "ct_unknown_selections": sum(any(s.startswith("outcome=Unknown") for s in r["ct_selection"]) for r in measured),
        "ct_no_run": sum(r["selected_count"] == 0 for r in measured),
        "failing_cases": failing,
        "ct_case_miss_rate": round(sum(len(r["missed_cases"]) for r in detected) / failing, 4) if failing else None,
        "ct_bugs_missed": sum(len(r["missed_cases"]) == len(r["failing_cases"]) for r in detected),
        "hint_case_miss_rate": round(sum(len(r["hint_missed_cases"]) for r in detected) / failing, 4) if failing else None,
        "hint_bugs_missed": sum(len(r["hint_missed_cases"]) == len(r["failing_cases"]) for r in detected),
        "median_ct_selection_share": median([r["selected_count"] / r["suite_cases"] for r in measured]),
        "median_hint_selection_share": median([r["hint_count"] / r["suite_cases"] for r in measured]),
        "median_verdict_time_ratio": median(ratios),
        "verdicts_reached": len(ratios),
        "median_full_seconds": median([r["full_seconds"] for r in measured]),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    if "--summary" in sys.argv:
        print(json.dumps(summarize(sys.argv[-1]), indent=1))
        return
    parser.add_argument("--repo", required=True)
    parser.add_argument("--lang", choices=["python", "dotnet"], required=True)
    parser.add_argument("--miller", required=True)
    parser.add_argument("--head", default="HEAD")
    parser.add_argument("--paths", nargs="+", default=["src"])
    parser.add_argument("--commits", type=int, default=50)
    parser.add_argument("--tries", type=int, default=4)
    parser.add_argument("--out", required=True)
    parser.add_argument("--selection-only", action="store_true",
                        help="record CT's selection decision only; skip the green baseline and ground-truth runs")
    replay(parser.parse_args())


if __name__ == "__main__":
    main()
