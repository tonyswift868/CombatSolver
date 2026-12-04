
"""Check real production materialization and rejection of malformed choice groups."""

import argparse
import json
from pathlib import Path
import unittest


class ChoiceGroups(unittest.TestCase):
    def read_rows(self, path):
        return [json.loads(line) for line in (self.evidence / path).read_text(encoding="utf-8").splitlines()]

    def checks(self, path):
        return {row["name"]: row for row in self.read_rows(path)}

    def test_seven_windows_reach_terminal(self):
        rows = self.checks("order-data-final/seven-window/group-checks.jsonl")
        self.assertTrue(rows["original"]["ok"], rows["original"])
        self.assertEqual(rows["original"]["turn"], 1)
        self.assertEqual(rows["terminal"]["code"], "replay_state_divergence")

    def test_single_native_batch_and_bad_choice_counts(self):
        rows = self.checks("order-data-dredge/group-checks.jsonl")
        self.assertTrue(rows["original"]["ok"], rows["original"])
        for name in ("wrong-card", "too-few", "too-many"):
            self.assertFalse(rows[name]["ok"], rows[name])
            self.assertEqual(rows[name]["code"], "replay_choice_mismatch")
        self.assertIn("ran out of cards before HotKernel choice group", rows["too-few"]["detail"])
        self.assertIn("unused Rust cards", rows["too-many"]["detail"])
        trace = self.read_rows("order-data-dredge/choice-order.jsonl")
        windows = [row for row in trace if row["type"] == "nativeBatch"]
        self.assertEqual(len(windows), 1)
        self.assertGreater(windows[0]["Max"], 1)
        self.assertEqual(windows[0]["count"], windows[0]["Max"])
        self.assertTrue(any(row.get("outcome") == "Victory" for row in trace))

    def test_metadata_and_extra_empty_window(self):
        rows = self.checks("order-data-final/seven-window/group-checks.jsonl")
        self.assertEqual(rows["wrong-card"]["code"], "replay_choice_mismatch")
        self.assertEqual(rows["wrong-pile"]["code"], "replay_choice_mismatch")
        self.assertIn("Choice source pile mismatch", rows["wrong-pile"]["detail"])
        other = self.checks("order-data-dredge/group-checks.jsonl")
        self.assertEqual(other["extra-window"]["code"], "replay_choice_mismatch")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("log", type=Path)
    args = parser.parse_args()
    ChoiceGroups.evidence = args.evidence
    with args.log.open("w", encoding="utf-8") as log:
        result = unittest.TextTestRunner(stream=log, verbosity=2).run(
            unittest.defaultTestLoader.loadTestsFromTestCase(ChoiceGroups)
        )
    failed = len(result.errors) + len(result.failures)
    print(f"choice_groups passed={result.testsRun - failed} failed={failed}")
    raise SystemExit(int(not result.wasSuccessful()))
