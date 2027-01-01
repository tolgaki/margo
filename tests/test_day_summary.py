"""The stored half of the day summary: its record, its IDs and its schedule.

Grouping a day into themes is model work and is not tested here.
"""

import contextlib
import io
import json
import os
from pathlib import Path
import re
import sys
import tempfile
import unittest
from unittest.mock import patch


REPO = Path(__file__).resolve().parents[1]
SCRIPTS = REPO / "skills/chief-of-staff/scripts"
sys.path.insert(0, str(SCRIPTS))

import margo_store  # noqa: E402
import proactive_state  # noqa: E402


PROCEDURE = (REPO / "skills/chief-of-staff/references/day-summary.md").read_text(encoding="utf-8")
THEME_STATUSES = {"new", "moved", "reversed", "same", "quiet", "closed"}


def documented_record():
    return json.loads(re.search(r"```json\n(.*?)\n```", PROCEDURE, re.S).group(1))


def documented_command(name):
    line = re.search(r"proactive_state\.py " + name + r" --json '(.*)'", PROCEDURE).group(1)
    return json.loads(line)


class DaySummaryTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        environment = patch.dict(os.environ, {
            "MARGO_ALLOW_UNSAFE_STATE_DIR": "1", "MARGO_CONFIG": str(root / "missing-config.json")})
        environment.start()
        self.addCleanup(environment.stop)
        self.state = ["--account", "dana@example.com", "--state-dir", str(root / "state")]
        conn = margo_store.connect("dana@example.com", root / "state")
        proactive_state.initialize(conn)
        conn.close()

    def run_state(self, *args, expect=0):
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = proactive_state.main([*self.state, *args])
        self.assertEqual(code, expect, err.getvalue())
        return json.loads(out.getvalue()) if expect == 0 else err.getvalue()

    def store(self, output_id, content):
        data = dict(documented_command("publication-record"), id=output_id, content=content)
        return self.run_state("publication-record", "--json", json.dumps(data))

    def stored_ids(self):
        rows = self.run_state("publication-list", "--limit", "200")
        return [row["publication_id"] for row in rows if row["publication_id"].startswith("day-summary-")]

    def test_record_example_round_trips_through_the_private_store(self):
        record = documented_record()
        output_id = "day-summary-" + record["date"]
        self.assertEqual(documented_command("publication-record")["id"], output_id)
        self.store(output_id, "Fictional summary\n\n```json\n" + json.dumps(record) + "\n```")
        self.assertEqual(self.stored_ids(), [output_id])
        shown = self.run_state("publication-show", output_id)
        block = re.search(r"```json\n(.*?)\n```", shown["content"], re.S).group(1)
        self.assertEqual(json.loads(block), record)
        self.assertEqual(shown["items"], [])

        self.assertEqual(set(record["sources"]), {"mail", "meetings", "chats", "channels"})
        for theme in record["themes"]:
            self.assertIn(theme["status"], THEME_STATUSES)
            for change in theme["changes"]:
                for side in ("from", "from_date", "from_link", "to", "date", "link"):
                    self.assertTrue(change[side], side)
        for source in ("mail", "meetings", "chats"):
            for gap in record["sources"][source]["gaps"]:
                self.assertLess(gap["start"], gap["end"])
        documented = set(re.findall(r"(?m)^\| `([a-z]+)` \|", PROCEDURE))
        self.assertEqual(documented, THEME_STATUSES)

    def test_stored_day_is_immutable_and_corrections_are_listed(self):
        self.store("day-summary-2026-09-03", "first")
        data = dict(documented_command("publication-record"), content="changed")
        self.run_state("publication-record", "--json", json.dumps(data), expect=2)
        self.store("day-summary-2026-09-03-r2", "changed")
        self.assertEqual(set(self.stored_ids()), {"day-summary-2026-09-03", "day-summary-2026-09-03-r2"})

    def test_earlier_days_are_found_by_date_after_backfill(self):
        for day in ("2026-09-03", "2026-09-01", "2026-09-02"):
            self.store("day-summary-" + day, "Fictional " + day)
        self.assertEqual(max(self.stored_ids()), "day-summary-2026-09-03")
        self.assertEqual(self.run_state("publication-show", "day-summary-2026-09-01")["content"],
                         "Fictional 2026-09-01")

    def test_documented_coverage_command_is_accepted(self):
        started = self.run_state("coverage-start", "--json", json.dumps(documented_command("coverage-start")))
        self.assertEqual(started["status"], "running")
        friday_to_monday = 3 * 24 * 3600
        self.assertGreater(documented_command("coverage-start")["cadence_seconds"], friday_to_monday)
        sweep = dict(documented_command("coverage-start"), scope={"folder": "inbox"})
        other = self.run_state("coverage-start", "--json", json.dumps(sweep))
        self.assertNotEqual(started["source_key"], other["source_key"])

    def test_schedule_leaves_the_queue_alone_and_sends_nothing(self):
        text = (REPO / "automations/day-summary.md").read_text(encoding="utf-8")
        flat = " ".join(text.split())
        for phrase in ("`references/day-summary.md`", "never call `ask_user`", "nothing is sent, posted, RSVP'd",
                       "does not lease, drain or acknowledge the notification queue",
                       "publication receipt", "Never present a partial read as the whole day"):
            self.assertIn(phrase, flat)
        self.assertNotIn("queue-drain", PROCEDURE)


if __name__ == "__main__":
    unittest.main()
