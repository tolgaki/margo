import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "skills/chief-of-staff/scripts/request_state.py"
sys.path.insert(0, str(SCRIPT.parent))
from margo_store import StateError  # noqa: E402
from request_state import RequestStore, plan, request_identity  # noqa: E402


def sample(channel="teams", ref="teams:activity-1"):
    return {
        "title": "Q3 budget summary",
        "goal": "Collect the Q3 numbers from Dana and the roadmap from Lee, then summarize them.",
        "origin": {"channel": channel, "ref": ref},
        "tasks": [
            {"key": "context", "title": "Find the Q3 thread", "kind": "research"},
            {"key": "ask-dana", "title": "Ask Dana for the Q3 numbers", "kind": "message", "depends_on": ["context"],
             "counterpart": {"name": "Dana Example", "id": "dana-id"}},
            {"key": "dana-reply", "title": "Dana's numbers", "kind": "await_reply", "depends_on": ["ask-dana"],
             "counterpart": {"name": "Dana Example", "id": "dana-id", "address": "Dana@Example.com"},
             "follow_up_at": "2026-01-05T09:00:00-08:00"},
            {"key": "lee-reply", "title": "Lee's roadmap", "kind": "await_reply",
             "counterpart": {"name": "Lee Example"}},
            {"key": "report", "title": "Summarize for the manager", "kind": "report",
             "depends_on": ["dana-reply", "lee-reply"]},
        ],
    }


class RequestStateTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        # A cleanup, not tearDown: cleanups run last-in first-out after tearDown, so every store opened later
        # closes before the directory goes (Windows refuses to delete an open SQLite file).
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.account = "request-fixture@example.com"
        os.environ["MARGO_ALLOW_UNSAFE_STATE_DIR"] = "1"
        self.state = str(self.root / "state")
        self.env = dict(os.environ, COPILOT_HOME=str(self.root / "home"), MARGO_ACCOUNT=self.account,
                        MARGO_STATE_DIR=self.state)

    def store(self, read_only=False):
        store = RequestStore(self.account, self.state, read_only=read_only)
        self.addCleanup(store.close)
        return store

    def call(self, *args, payload=None, code=0):
        result = subprocess.run([sys.executable, "-B", str(SCRIPT), *args], env=self.env,
                                input=json.dumps(payload) if payload is not None else None,
                                capture_output=True, text=True)
        self.assertEqual(result.returncode, code, result.stderr)
        return json.loads(result.stdout if code == 0 else result.stderr)

    def test_reads_never_initialize_state(self):
        self.assertEqual(self.call("digest", code=2)["code"], "not_initialized")
        self.assertFalse((self.root / "state").exists())
        self.call("init")
        self.assertEqual(self.call("digest"), {"count": 0, "text": "No open requests."})

    def test_plan_validation(self):
        with self.assertRaisesRegex(StateError, "depends_on must name earlier task keys"):
            plan(dict(sample(), tasks=[{"key": "a", "title": "A", "kind": "research", "depends_on": ["b"]},
                                       {"key": "b", "title": "B", "kind": "research"}]))
        with self.assertRaisesRegex(StateError, "needs the counterpart"):
            plan(dict(sample(), tasks=[{"key": "a", "title": "A", "kind": "await_reply"}]))
        with self.assertRaisesRegex(StateError, "only an await_reply task has follow_up_at"):
            plan(dict(sample(), tasks=[{"key": "a", "title": "A", "kind": "research", "follow_up_at": "2026-01-01T00:00:00Z"}]))
        with self.assertRaisesRegex(StateError, "origin channel"):
            plan(sample(channel="fax"))
        self.assertEqual(plan(sample())["tasks"][2]["follow_up_at"], "2026-01-05T17:00:00.000000+00:00")

    def test_create_is_replay_safe_by_key(self):
        store = self.store()
        first = store.create("teams:activity-1", sample())
        self.assertTrue(first["created"])
        self.assertEqual(first["id"], request_identity(self.account, "teams:activity-1"))
        self.assertEqual(first["ready"], ["context", "lee-reply"])
        self.assertEqual(first["waiting_on"], ["Dana Example", "Lee Example"])
        again = store.create("teams:activity-1", sample())
        self.assertFalse(again["created"])
        self.assertEqual(again["revision"], first["revision"])
        with self.assertRaisesRegex(StateError, "different plan"):
            store.create("teams:activity-1", dict(sample(), title="Something else"))

    def test_reply_follow_up_and_close_across_the_cli(self):
        request = self.call("create", "teams:activity-1", "--input", "-", payload=sample())
        rid = request["id"]
        # Before the ask went out nothing waits: no reminder, and a message from Dana is not her reply.
        self.assertEqual(self.call("due", "--now", "2026-01-06T00:00:00Z")["due"], [])
        self.assertEqual(self.call("reply", "--input", "-", payload={
            "sender_id": "dana-id", "message_ref": "early", "received_at": "2026-01-01T00:00:00Z"})["matched"], [])
        updated = self.call("update", rid, "--revision", "1", "--input", "-", payload={
            "tasks": [{"key": "context", "state": "done", "result": "https://example.com/thread"},
                      {"key": "ask-dana", "state": "done"},
                      {"key": "dana-reply", "state": "waiting", "conversation": "conv-dana"},
                      {"key": "lee-reply", "state": "waiting", "conversation": "conv-lee"}],
            "note": "Dana is out on Friday."})
        self.assertEqual(updated["revision"], 2)
        self.assertIsNotNone(updated["tasks"][2]["asked_at"])
        self.assertEqual(self.call("update", rid, "--revision", "1", "--input", "-", payload={"note": "x"}, code=2)["error"],
                         "stale request revision; show the request again")

        due = self.call("due", "--now", "2026-01-06T00:00:00Z")["due"]
        self.assertEqual([(item["task_key"], item["counterpart"]["name"]) for item in due], [("dana-reply", "Dana Example")])
        self.call("remind", rid, "dana-reply")
        self.assertEqual(self.call("due", "--now", "2026-01-06T00:00:00Z")["due"], [])

        # A message from someone else in Dana's chat is not Dana's reply; Lee has no id, so the conversation decides.
        self.assertEqual(self.call("reply", "--input", "-", payload={
            "sender_id": "someone", "conversation": "conv-dana", "message_ref": "m0",
            "received_at": "2026-01-02T00:00:00Z"})["matched"], [])
        matched = self.call("reply", "--input", "-", payload={
            "sender_address": "DANA@example.com", "message_ref": "m1", "excerpt": "Numbers attached.",
            "received_at": "2026-01-02T00:00:00Z"})["matched"]
        self.assertEqual([item["task_key"] for item in matched], ["dana-reply"])
        matched = self.call("reply", "--input", "-", payload={
            "sender_id": "lee-id", "conversation": "conv-lee", "message_ref": "m2",
            "received_at": "2026-01-02T00:00:00Z"})["matched"]
        self.assertEqual([item["task_key"] for item in matched], ["lee-reply"])
        # A redelivered message is a replay: it completes nothing, even a task that started waiting since.
        self.assertEqual(self.call("reply", "--input", "-", payload={
            "sender_id": "lee-id", "conversation": "conv-lee", "message_ref": "m2",
            "received_at": "2026-01-02T00:00:00Z"}), {"matched": [], "message_ref": "m2", "replayed": True})

        shown = self.call("show", rid)
        self.assertEqual(shown["ready"], ["report"])
        self.assertEqual(shown["tasks"][2]["reply"]["excerpt"], "Numbers attached.")
        digest = self.call("digest")["text"]
        self.assertIn("4 of 5 sub-tasks done", digest)
        self.assertIn("next: Summarize for the manager", digest)

        closed = self.call("close", rid, "--revision", str(shown["revision"]), "--state", "done", "--summary", "Sent.")
        self.assertEqual(closed["state"], "done")
        self.assertEqual(self.call("digest")["text"], "No open requests.")
        self.assertEqual(self.call("remind", rid, "dana-reply", code=2)["error"], "request is done")

    def test_cancel_cancels_open_sub_tasks(self):
        store = self.store()
        rid = store.create("email:1", sample(channel="email", ref="mail:1"))["id"]
        closed = store.close_request(rid, 1, "cancelled", "No longer needed.")
        self.assertEqual({task["state"] for task in closed["tasks"]}, {"cancelled"})
        self.assertEqual(store.reply({"sender_id": "dana-id", "message_ref": "m", "received_at": "2026-01-02T00:00:00Z"}),
                         {"matched": [], "message_ref": "m", "replayed": False})

    def test_accounts_are_isolated(self):
        self.store().create("teams:activity-1", sample())
        other = RequestStore("someone-else@example.com", self.state)
        self.addCleanup(other.close)
        self.assertEqual(other.list("all")["requests"], [])


if __name__ == "__main__":
    unittest.main()
