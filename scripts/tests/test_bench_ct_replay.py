from __future__ import annotations

import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).resolve().parents[1] / "bench-ct-replay.py"
SPEC = importlib.util.spec_from_file_location("bench_ct_replay", SCRIPT)
assert SPEC is not None and SPEC.loader is not None
replay = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = replay
SPEC.loader.exec_module(replay)


def git(root: Path, *args: str) -> str:
    return subprocess.run(["git", *args], cwd=root, check=True, text=True, capture_output=True).stdout.strip()


class BenchCtReplayTests(unittest.TestCase):
    def repo(self, before: str, after: str) -> tuple[Path, str]:
        root = Path(tempfile.mkdtemp())
        git(root, "init", "-q")
        git(root, "config", "user.email", "t@example.com")
        git(root, "config", "user.name", "t")
        (root / "src").mkdir()
        (root / "src/app.py").write_text(before)
        git(root, "add", ".")
        git(root, "commit", "-qm", "base")
        (root / "src/app.py").write_text(after)
        git(root, "commit", "-qam", "change")
        return root, git(root, "rev-parse", "HEAD")

    def test_mutants_flip_an_operator_on_an_added_line_outside_strings(self):
        root, commit = self.repo("def f(x):\n    return 1\n", 'def f(x):\n    if x == "a == b":\n        return 1\n')

        candidates = replay.mutants(root, commit, replay.Python(root))

        self.assertIn(("src/app.py", 2, "==", '    if x != "a == b":'), candidates)
        self.assertFalse(any(mutated == '    if x == "a != b":' for *_, mutated in candidates))

    def test_pure_deletion_still_offers_mutants_near_the_hunk(self):
        root, commit = self.repo("def f(x):\n    if x is None:\n        return 0\n    y = 1\n    return y\n",
                                 "def f(x):\n    if x is None:\n        return 0\n    return 1\n")

        candidates = replay.mutants(root, commit, replay.Python(root))

        self.assertTrue(any(line == 2 and mutated.strip() == "if x is not None:" for _, line, _, mutated in candidates))

    def test_python_case_id_maps_dotted_class_to_its_test_file(self):
        root = Path(tempfile.mkdtemp())
        (root / "tests").mkdir()
        (root / "tests/test_basic.py").write_text("")

        self.assertEqual("py-test:tests/test_basic.py", replay.Python(root).case_id("tests.test_basic.TestApp"))

    def test_summary_scores_misses_against_failing_cases(self):
        rows = [
            {"outcome": "detected", "failing_cases": ["a", "b"], "missed_cases": ["b"], "hint_missed_cases": [],
             "selected_count": 1, "suite_cases": 10, "hint_count": 2, "ct_selection": ["selected=1"],
             "ct_verdict_seconds": 1.0, "full_seconds": 4.0},
            {"outcome": "detected", "failing_cases": ["c"], "missed_cases": ["c"], "hint_missed_cases": ["c"],
             "selected_count": 0, "suite_cases": 10, "hint_count": 0, "ct_selection": ["outcome=Unknown"],
             "ct_verdict_seconds": None, "full_seconds": 4.0},
        ]
        path = Path(tempfile.mkdtemp()) / "rows.jsonl"
        path.write_text("\n".join(json.dumps(row) for row in rows))

        summary = replay.summarize(str(path))

        self.assertEqual(round(2 / 3, 4), summary["ct_case_miss_rate"])
        self.assertEqual(1, summary["ct_bugs_missed"])
        self.assertEqual(1, summary["ct_unknown_selections"])
        self.assertEqual(0.25, summary["median_verdict_time_ratio"])


if __name__ == "__main__":
    unittest.main()
