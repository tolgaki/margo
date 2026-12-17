#!/usr/bin/env python3
"""Requests the user gave Margo, their sub-tasks and the replies they wait on.

A request is one ask from the user (Teams, email, voice or a desktop chat) that
Margo breaks into sub-tasks: research, messages to other people, replies she
waits for, preparation and the report back. This store keeps that plan and its
progress only. Obligations stay in the work ledger, exact outward actions and
their approvals in the action desk, and attempts in task runs; a sub-task links
to them by reference and never copies or grants an approval. Nothing here sends
anything or reaches the network.

  create KEY --input FILE      record a new request and its sub-tasks (replay-safe)
  update ID --revision N --input FILE
                               change sub-tasks, add sub-tasks or add a note
  reply --input FILE           match a received message to the sub-tasks waiting on its sender
  due [--now TIME]             replies past their follow-up time, not yet reminded about
  remind ID TASK [--next TIME] record that the user was reminded about a missing reply
  close ID --revision N --state done|cancelled --summary TEXT
  list, show ID, digest        read views; they never initialize state
Use - as FILE for private stdin.
"""

import argparse
import sqlite3
import sys
from pathlib import Path

import margo_store
from margo_store import (NotInitialized, StateError, add_state_arguments, canonical_json, parse_json,
                         resolve_account, utc_now, validate_timestamp)
from work_ledger import digest


KINDS = ("research", "message", "await_reply", "prepare", "report", "other")
TASK_STATES = ("pending", "in_progress", "waiting", "done", "blocked", "skipped", "cancelled")
CLOSED_TASK = ("done", "skipped", "cancelled")
CHANNELS = ("teams", "email", "voice", "desktop")
CLOSE_STATES = ("done", "cancelled")
LIST_STATES = ("open", "done", "cancelled", "all")
MAX_TASKS = 25
MAX_NOTES = 20
INPUT_LIMIT = 65536
PLAN_KEYS = ("title", "goal", "origin", "tasks")
TASK_KEYS = ("key", "title", "kind", "depends_on", "counterpart", "follow_up_at", "note")
CHANGE_KEYS = ("key", "state", "result", "conversation", "follow_up_at", "counterpart")
UPDATE_KEYS = ("tasks", "add_tasks", "note")
REPLY_KEYS = ("sender_id", "sender_address", "conversation", "message_ref", "excerpt", "received_at")
COUNTERPART_KEYS = ("name", "id", "address")
SCHEMA = """
CREATE TABLE IF NOT EXISTS request_meta (key TEXT PRIMARY KEY,value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS requests (
 id TEXT PRIMARY KEY,account TEXT NOT NULL,content_hash TEXT NOT NULL,revision INTEGER NOT NULL,
 state TEXT NOT NULL,data TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS request_tasks (
 request_id TEXT NOT NULL REFERENCES requests(id),task_key TEXT NOT NULL,position INTEGER NOT NULL,
 state TEXT NOT NULL,data TEXT NOT NULL,updated_at TEXT NOT NULL,PRIMARY KEY(request_id,task_key)
);
CREATE TABLE IF NOT EXISTS request_events (
 seq INTEGER PRIMARY KEY AUTOINCREMENT,request_id TEXT NOT NULL REFERENCES requests(id),
 revision INTEGER NOT NULL,event TEXT NOT NULL,data TEXT NOT NULL,created_at TEXT NOT NULL
);
"""
TABLES = ("request_events", "request_meta", "request_tasks", "requests")


def text(value, field, maximum):
    if type(value) is not str or not value.strip() or len(value) > maximum:
        raise StateError("%s must be a nonempty string of at most %d characters" % (field, maximum))
    return value


def optional(value, field, maximum):
    return None if value is None else text(value, field, maximum)


def stamp(value, field):
    if type(value) is not str:
        raise StateError(field + " must be an ISO-8601 datetime with an explicit timezone")
    return validate_timestamp(value)


def obj(value, field, allowed, required):
    if type(value) is not dict:
        raise StateError(field + " must be an object")
    for key in value:
        if key not in allowed:
            raise StateError("%s accepts only %s" % (field, ", ".join(allowed)))
    for key in required:
        if key not in value:
            raise StateError("%s requires %s" % (field, key))
    return value


def ascii_lower(value):
    return "".join(chr(ord(c) + 32) if "A" <= c <= "Z" else c for c in value)


def task_key(value):
    text(value, "task key", 64)
    for index, c in enumerate(value):
        if not ("a" <= c <= "z" or "0" <= c <= "9" or (index and c in "-_")):
            raise StateError("task key must be lowercase letters, digits, - and _, starting with a letter or digit")
    return value


def counterpart(value):
    if value is None:
        return None
    obj(value, "counterpart", COUNTERPART_KEYS, ("name",))
    return {"name": text(value["name"], "counterpart name", 200),
            "id": optional(value.get("id"), "counterpart id", 200),
            "address": optional(value.get("address"), "counterpart address", 320)}


def task_definition(value, known):
    obj(value, "task", TASK_KEYS, ("key", "title", "kind"))
    key = task_key(value["key"])
    if key in known:
        raise StateError("duplicate task key: " + key)
    if value["kind"] not in KINDS:
        raise StateError("task kind must be one of " + ", ".join(KINDS))
    depends = value.get("depends_on", [])
    if type(depends) is not list or len(depends) > MAX_TASKS:
        raise StateError("depends_on must be a list of earlier task keys")
    for name in depends:
        if type(name) is not str or name not in known:
            raise StateError("depends_on must name earlier task keys")
    if len(set(depends)) != len(depends):
        raise StateError("depends_on must not repeat a task key")
    person = counterpart(value.get("counterpart"))
    follow_up = value.get("follow_up_at")
    if value["kind"] == "await_reply":
        if person is None:
            raise StateError("an await_reply task needs the counterpart it waits on")
        follow_up = None if follow_up is None else stamp(follow_up, "follow_up_at")
    elif follow_up is not None:
        raise StateError("only an await_reply task has follow_up_at")
    return {"key": key, "title": text(value["title"], "task title", 200), "kind": value["kind"],
            "depends_on": list(depends), "counterpart": person, "follow_up_at": follow_up,
            "note": optional(value.get("note"), "task note", 1000)}


def plan(value):
    obj(value, "request", PLAN_KEYS, PLAN_KEYS)
    origin = obj(value["origin"], "origin", ("channel", "ref"), ("channel", "ref"))
    if origin["channel"] not in CHANNELS:
        raise StateError("origin channel must be one of " + ", ".join(CHANNELS))
    tasks = value["tasks"]
    if type(tasks) is not list or not 1 <= len(tasks) <= MAX_TASKS:
        raise StateError("tasks must be a list of 1 to %d sub-tasks" % MAX_TASKS)
    known = []
    definitions = []
    for item in tasks:
        definition = task_definition(item, known)
        known.append(definition["key"])
        definitions.append(definition)
    return {"title": text(value["title"], "title", 200), "goal": text(value["goal"], "goal", 2000),
            "origin": {"channel": origin["channel"], "ref": text(origin["ref"], "origin ref", 500)},
            "tasks": definitions}


def request_identity(account, key):
    text(key, "request key", 500)
    return "req_" + digest([account, key])[:32]


def load(path):
    if path == "-":
        raw = sys.stdin.read(INPUT_LIMIT + 1)
    else:
        with Path(path).expanduser().open(encoding="utf-8") as stream:
            raw = stream.read(INPUT_LIMIT + 1)
    if len(raw) > INPUT_LIMIT:
        raise StateError("request input exceeds 64 KiB of text")
    return parse_json(raw)


def limit(value, field):
    if not 1 <= value <= 100:
        raise StateError(field + " must be between 1 and 100")
    return value


class RequestStore:
    def __init__(self, account=None, state_root=None, read_only=False):
        self.account = resolve_account(account)
        self.read_only = read_only
        self.conn = margo_store.connect(self.account, state_root, read_only=read_only)
        try:
            self._initialize()
        except Exception:
            self.conn.close()
            raise

    def close(self):
        self.conn.close()

    def transaction(self):
        return margo_store.transaction(self.conn, read_only=self.read_only)

    def _initialize(self):
        with self.transaction():
            tables = sorted(row[0] for row in self.conn.execute(
                "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'request%'"))
            marker = self.conn.execute("SELECT value FROM margo_meta WHERE key='request_schema_version'").fetchone()
            if not tables and marker is None:
                if self.read_only:
                    raise NotInitialized("Request state is not initialized; record a request first.")
            elif tuple(tables) != TABLES or marker is None or marker[0] != "1":
                raise StateError("incomplete or incompatible request schema; explicit recovery required")
            if not self.read_only:
                for statement in SCHEMA.split(";"):
                    if statement.strip():
                        self.conn.execute(statement)
                self.conn.execute("INSERT OR IGNORE INTO request_meta VALUES('schema_version','1')")
                self.conn.execute("INSERT OR IGNORE INTO margo_meta VALUES('request_schema_version','1')")

    def _request(self, request_id):
        if type(request_id) is not str:
            raise StateError("unknown request")
        row = self.conn.execute("SELECT * FROM requests WHERE id=? AND account=?",
                                (request_id, self.account)).fetchone()
        if row is None:
            raise StateError("unknown request")
        return row

    def _tasks(self, request_id):
        return self.conn.execute("SELECT * FROM request_tasks WHERE request_id=? ORDER BY position",
                                 (request_id,)).fetchall()

    def _event(self, request_id, event, data):
        now = utc_now()
        self.conn.execute("UPDATE requests SET revision=revision+1,updated_at=? WHERE id=?", (now, request_id))
        revision = self._request(request_id)["revision"]
        self.conn.execute("INSERT INTO request_events(request_id,revision,event,data,created_at) VALUES(?,?,?,?,?)",
                          (request_id, revision, event, canonical_json(data), now))

    def _insert_task(self, request_id, position, definition, now):
        data = {"definition": definition, "result": None, "conversation": None, "asked_at": None,
                "reminded_at": None, "reply": None}
        self.conn.execute("INSERT INTO request_tasks VALUES(?,?,?,?,?,?)",
                          (request_id, definition["key"], position, "pending", canonical_json(data), now))

    def create(self, key, value):
        request_id = request_identity(self.account, key)
        data = plan(value)
        content = digest(data)
        with self.transaction():
            existing = self.conn.execute("SELECT content_hash FROM requests WHERE id=?", (request_id,)).fetchone()
            if existing is not None:
                if existing["content_hash"] != content:
                    raise StateError("this request key already holds a different plan; update that request instead")
                result = self._show(request_id)
                result["created"] = False
                return result
            now = utc_now()
            stored = {"title": data["title"], "goal": data["goal"], "origin": data["origin"], "notes": [],
                      "summary": None}
            self.conn.execute("INSERT INTO requests VALUES(?,?,?,?,?,?,?,?)",
                              (request_id, self.account, content, 0, "open", canonical_json(stored), now, now))
            for position, definition in enumerate(data["tasks"]):
                self._insert_task(request_id, position, definition, now)
            self._event(request_id, "created", {"tasks": len(data["tasks"])})
            result = self._show(request_id)
            result["created"] = True
            return result

    def _open(self, request_id, revision):
        row = self._request(request_id)
        if row["state"] != "open":
            raise StateError("request is " + row["state"])
        if row["revision"] != revision:
            raise StateError("stale request revision; show the request again")
        return row

    def update(self, request_id, revision, value):
        obj(value, "update", UPDATE_KEYS, ())
        if not value:
            raise StateError("update needs tasks, add_tasks or note")
        with self.transaction():
            row = self._open(request_id, revision)
            rows = self._tasks(request_id)
            current = {task["task_key"]: task for task in rows}
            known = [task["task_key"] for task in rows]
            now = utc_now()
            changed = []
            changes = value.get("tasks", [])
            if type(changes) is not list or len(changes) > MAX_TASKS:
                raise StateError("tasks must be a list of sub-task changes")
            for change in changes:
                obj(change, "task change", CHANGE_KEYS, ("key",))
                key = change["key"]
                if type(key) is not str or key not in current:
                    raise StateError("unknown task key")
                if key in changed:
                    raise StateError("a task may change once per update")
                task = current[key]
                data = parse_json(task["data"])
                state = task["state"]
                if "state" in change:
                    if change["state"] not in TASK_STATES:
                        raise StateError("task state must be one of " + ", ".join(TASK_STATES))
                    state = change["state"]
                if "result" in change:
                    data["result"] = optional(change["result"], "task result", 2000)
                if "conversation" in change:
                    data["conversation"] = optional(change["conversation"], "task conversation", 500)
                definition = data["definition"]
                if "follow_up_at" in change:
                    if definition["kind"] != "await_reply":
                        raise StateError("only an await_reply task has follow_up_at")
                    follow_up = change["follow_up_at"]
                    definition["follow_up_at"] = None if follow_up is None else stamp(follow_up, "follow_up_at")
                if "counterpart" in change:
                    person = counterpart(change["counterpart"])
                    if definition["kind"] == "await_reply" and person is None:
                        raise StateError("an await_reply task needs the counterpart it waits on")
                    definition["counterpart"] = person
                if state == "waiting" and data["asked_at"] is None:
                    data["asked_at"] = now
                self.conn.execute("UPDATE request_tasks SET state=?,data=?,updated_at=? WHERE request_id=? AND task_key=?",
                                  (state, canonical_json(data), now, request_id, key))
                changed.append(key)
            additions = value.get("add_tasks", [])
            if type(additions) is not list or len(known) + len(additions) > MAX_TASKS:
                raise StateError("a request holds at most %d sub-tasks" % MAX_TASKS)
            added = []
            for item in additions:
                definition = task_definition(item, known)
                self._insert_task(request_id, len(known), definition, now)
                known.append(definition["key"])
                added.append(definition["key"])
            if "note" in value:
                stored = parse_json(row["data"])
                stored["notes"] = (stored["notes"] + [{"at": now, "text": text(value["note"], "note", 1000)}])[-MAX_NOTES:]
                self.conn.execute("UPDATE requests SET data=? WHERE id=?", (canonical_json(stored), request_id))
            self._event(request_id, "updated", {"added": added, "changed": changed, "note": "note" in value})
            return self._show(request_id)

    def close_request(self, request_id, revision, state, summary):
        if state not in CLOSE_STATES:
            raise StateError("a request closes as done or cancelled")
        summary = text(summary, "summary", 2000)
        with self.transaction():
            row = self._open(request_id, revision)
            now = utc_now()
            cancelled = []
            if state == "cancelled":
                for task in self._tasks(request_id):
                    if task["state"] not in CLOSED_TASK:
                        self.conn.execute("UPDATE request_tasks SET state='cancelled',updated_at=? WHERE request_id=? AND task_key=?",
                                          (now, request_id, task["task_key"]))
                        cancelled.append(task["task_key"])
            stored = parse_json(row["data"])
            stored["summary"] = summary
            self.conn.execute("UPDATE requests SET state=?,data=? WHERE id=?", (state, canonical_json(stored), request_id))
            self._event(request_id, "closed", {"state": state, "cancelled_tasks": cancelled})
            return self._show(request_id)

    def _waiting(self):
        """await_reply sub-tasks of open requests marked waiting (the ask went out), oldest request first."""
        rows = self.conn.execute(
            "SELECT r.id AS request_id,r.data AS request_data,t.task_key,t.state,t.data FROM requests r "
            "JOIN request_tasks t ON t.request_id=r.id WHERE r.account=? AND r.state='open' "
            "ORDER BY r.created_at,r.id,t.position", (self.account,)).fetchall()
        for row in rows:
            if row["state"] != "waiting":
                continue
            data = parse_json(row["data"])
            if data["definition"]["kind"] == "await_reply":
                yield row, data

    def reply(self, value):
        obj(value, "reply", REPLY_KEYS, ("message_ref", "received_at"))
        sender_id = optional(value.get("sender_id"), "sender_id", 200)
        address = optional(value.get("sender_address"), "sender_address", 320)
        conversation = optional(value.get("conversation"), "conversation", 500)
        if sender_id is None and address is None and conversation is None:
            raise StateError("a reply needs sender_id, sender_address or conversation")
        message_ref = text(value["message_ref"], "message_ref", 500)
        excerpt = optional(value.get("excerpt"), "excerpt", 1000)
        received = stamp(value["received_at"], "received_at")
        with self.transaction():
            seen = self.conn.execute(
                "SELECT e.data FROM request_events e JOIN requests r ON r.id=e.request_id "
                "WHERE r.account=? AND e.event='reply' ORDER BY e.seq", (self.account,)).fetchall()
            if any(parse_json(row["data"])["message_ref"] == message_ref for row in seen):
                return {"matched": [], "message_ref": message_ref, "replayed": True}
            matched = []
            for row, data in list(self._waiting()):
                person = data["definition"]["counterpart"]
                hit = (sender_id is not None and person["id"] == sender_id) or (
                    address is not None and person["address"] is not None
                    and ascii_lower(person["address"]) == ascii_lower(address)) or (
                    conversation is not None and person["id"] is None and person["address"] is None
                    and data["conversation"] == conversation)
                if not hit:
                    continue
                request_data = parse_json(row["request_data"])
                matched.append({"request_id": row["request_id"], "request_title": request_data["title"],
                                "task_key": row["task_key"], "task_title": data["definition"]["title"],
                                "counterpart": person})
            for match in matched:
                task = self.conn.execute("SELECT data FROM request_tasks WHERE request_id=? AND task_key=?",
                                         (match["request_id"], match["task_key"])).fetchone()
                data = parse_json(task["data"])
                data["reply"] = {"message_ref": message_ref, "excerpt": excerpt, "received_at": received}
                self.conn.execute("UPDATE request_tasks SET state='done',data=?,updated_at=? WHERE request_id=? AND task_key=?",
                                  (canonical_json(data), utc_now(), match["request_id"], match["task_key"]))
                self._event(match["request_id"], "reply", {"task": match["task_key"], "message_ref": message_ref})
            return {"matched": matched, "message_ref": message_ref, "replayed": False}

    def due(self, now=None):
        now = utc_now() if now is None else stamp(now, "now")
        with self.transaction():
            due = []
            for row, data in self._waiting():
                follow_up = data["definition"]["follow_up_at"]
                reminded = data["reminded_at"]
                if follow_up is None or follow_up > now or (reminded is not None and reminded >= follow_up):
                    continue
                due.append({"request_id": row["request_id"], "request_title": parse_json(row["request_data"])["title"],
                            "task_key": row["task_key"], "task_title": data["definition"]["title"],
                            "counterpart": data["definition"]["counterpart"], "asked_at": data["asked_at"],
                            "follow_up_at": follow_up, "reminded_at": reminded})
            return {"due": due, "now": now}

    def remind(self, request_id, key, next_at=None):
        next_at = None if next_at is None else stamp(next_at, "next")
        with self.transaction():
            row = self._request(request_id)
            if row["state"] != "open":
                raise StateError("request is " + row["state"])
            task = self.conn.execute("SELECT * FROM request_tasks WHERE request_id=? AND task_key=?",
                                     (request_id, key)).fetchone()
            if task is None:
                raise StateError("unknown task key")
            data = parse_json(task["data"])
            if data["definition"]["kind"] != "await_reply" or task["state"] in CLOSED_TASK:
                raise StateError("only an open await_reply task can be reminded about")
            now = utc_now()
            data["reminded_at"] = now
            if next_at is not None:
                data["definition"]["follow_up_at"] = next_at
            self.conn.execute("UPDATE request_tasks SET data=?,updated_at=? WHERE request_id=? AND task_key=?",
                              (canonical_json(data), now, request_id, key))
            self._event(request_id, "reminded", {"task": key, "next": next_at})
            return {"request_id": request_id, "task_key": key, "reminded_at": now,
                    "follow_up_at": data["definition"]["follow_up_at"]}

    def _show(self, request_id):
        row = self._request(request_id)
        stored = parse_json(row["data"])
        tasks = []
        states = {}
        for task in self._tasks(request_id):
            states[task["task_key"]] = task["state"]
        counts = {}
        ready = []
        waiting_on = []
        for task in self._tasks(request_id):
            data = parse_json(task["data"])
            definition = data["definition"]
            state = task["state"]
            counts[state] = counts.get(state, 0) + 1
            is_ready = state == "pending" and all(states[name] in ("done", "skipped") for name in definition["depends_on"])
            if is_ready:
                ready.append(definition["key"])
            if definition["kind"] == "await_reply" and state not in CLOSED_TASK:
                waiting_on.append(definition["counterpart"]["name"])
            tasks.append({"key": definition["key"], "title": definition["title"], "kind": definition["kind"],
                          "state": state, "depends_on": definition["depends_on"],
                          "counterpart": definition["counterpart"], "follow_up_at": definition["follow_up_at"],
                          "note": definition["note"], "result": data["result"], "conversation": data["conversation"],
                          "asked_at": data["asked_at"], "reminded_at": data["reminded_at"], "reply": data["reply"],
                          "ready": is_ready, "updated_at": task["updated_at"]})
        return {"id": row["id"], "revision": row["revision"], "state": row["state"], "title": stored["title"],
                "goal": stored["goal"], "origin": stored["origin"], "notes": stored["notes"],
                "summary": stored["summary"], "tasks": tasks, "counts": counts, "ready": ready,
                "waiting_on": waiting_on, "created_at": row["created_at"], "updated_at": row["updated_at"]}

    def show(self, request_id):
        with self.transaction():
            result = self._show(request_id)
            result["events"] = [
                {"revision": event["revision"], "event": event["event"], "data": parse_json(event["data"]),
                 "at": event["created_at"]}
                for event in self.conn.execute(
                    "SELECT * FROM request_events WHERE request_id=? ORDER BY seq DESC LIMIT 50", (request_id,))]
            return result

    def _ids(self, state, count):
        if state == "all":
            rows = self.conn.execute("SELECT id FROM requests WHERE account=? ORDER BY created_at DESC,id LIMIT ?",
                                     (self.account, count))
        else:
            rows = self.conn.execute(
                "SELECT id FROM requests WHERE account=? AND state=? ORDER BY created_at DESC,id LIMIT ?",
                (self.account, state, count))
        return [row["id"] for row in rows]

    def list(self, state="open", count=20):
        if state not in LIST_STATES:
            raise StateError("state must be one of " + ", ".join(LIST_STATES))
        limit(count, "list limit")
        with self.transaction():
            requests = []
            for request_id in self._ids(state, count):
                item = self._show(request_id)
                requests.append({key: item[key] for key in (
                    "id", "revision", "state", "title", "origin", "counts", "ready", "waiting_on", "created_at",
                    "updated_at")})
            return {"requests": requests, "state": state}

    def digest(self, count=10):
        limit(count, "digest limit")
        with self.transaction():
            lines = []
            for request_id in self._ids("open", count):
                item = self._show(request_id)
                done = sum(1 for task in item["tasks"] if task["state"] in ("done", "skipped"))
                line = "- %s [%s] from %s on %s: %d of %d sub-tasks done" % (
                    item["title"], item["id"], item["origin"]["channel"], item["created_at"][:10], done,
                    len(item["tasks"]))
                if item["waiting_on"]:
                    line += "; waiting on " + ", ".join(item["waiting_on"])
                follow_ups = sorted(task["follow_up_at"] for task in item["tasks"]
                                    if task["kind"] == "await_reply" and task["state"] not in CLOSED_TASK
                                    and task["follow_up_at"] is not None)
                if follow_ups:
                    line += "; follow up from " + follow_ups[0][:16].replace("T", " ") + " UTC"
                titles = [task["title"] for task in item["tasks"] if task["ready"]]
                if titles:
                    line += "; next: " + "; ".join(titles)
                lines.append(line)
            text_value = "Open requests (%d):\n%s" % (len(lines), "\n".join(lines)) if lines else "No open requests."
            return {"count": len(lines), "text": text_value}


def parser():
    root = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    add_state_arguments(root)
    commands = root.add_subparsers(dest="command", required=True)
    commands.add_parser("init", help="explicitly initialize private request state")
    command = commands.add_parser("record-id", help="the request ID for a key, without opening storage")
    command.add_argument("key")
    command = commands.add_parser("create", help="record a request and its sub-tasks; replay-safe by key")
    command.add_argument("key")
    command.add_argument("--input", required=True)
    command = commands.add_parser("update", help="change sub-tasks, add sub-tasks or add a note")
    command.add_argument("id")
    command.add_argument("--revision", type=int, required=True)
    command.add_argument("--input", required=True)
    command = commands.add_parser("reply", help="match a received message to the sub-tasks waiting on its sender")
    command.add_argument("--input", required=True)
    command = commands.add_parser("due", help="replies past their follow-up time, not yet reminded about")
    command.add_argument("--now")
    command = commands.add_parser("remind", help="record that the user was reminded about a missing reply")
    command.add_argument("id")
    command.add_argument("task")
    command.add_argument("--next")
    command = commands.add_parser("close", help="close a request as done or cancelled")
    command.add_argument("id")
    command.add_argument("--revision", type=int, required=True)
    command.add_argument("--state", required=True)
    command.add_argument("--summary", required=True)
    command = commands.add_parser("list", help="read requests without initialization")
    command.add_argument("--state", default="open")
    command.add_argument("--limit", type=int, default=20)
    command = commands.add_parser("show", help="read one request and its recent events")
    command.add_argument("id")
    command = commands.add_parser("digest", help="a short text summary of the open requests")
    command.add_argument("--limit", type=int, default=10)
    return root


def main(argv=None):
    args = parser().parse_args(argv)
    store = None
    try:
        if args.command == "record-id":
            print(canonical_json({"id": request_identity(resolve_account(args.account), args.key)}))
            return 0
        store = RequestStore(args.account, args.state_dir,
                             read_only=args.command in ("list", "show", "digest", "due"))
        if args.command == "init":
            result = {"account": store.account, "schema_version": "1", "initialized": True}
        elif args.command == "create":
            result = store.create(args.key, load(args.input))
        elif args.command == "update":
            result = store.update(args.id, args.revision, load(args.input))
        elif args.command == "reply":
            result = store.reply(load(args.input))
        elif args.command == "due":
            result = store.due(args.now)
        elif args.command == "remind":
            result = store.remind(args.id, args.task, args.next)
        elif args.command == "close":
            result = store.close_request(args.id, args.revision, args.state, args.summary)
        elif args.command == "list":
            result = store.list(args.state, args.limit)
        elif args.command == "show":
            result = store.show(args.id)
        else:
            result = store.digest(args.limit)
        print(canonical_json(result))
        return 0
    except (StateError, OSError, sqlite3.Error, UnicodeError) as exc:
        result = {"error": str(exc), "command": args.command}
        if isinstance(exc, NotInitialized):
            result["code"] = "not_initialized"
        print(canonical_json(result), file=sys.stderr)
        return 2
    finally:
        if store is not None:
            store.close()


if __name__ == "__main__":
    sys.exit(main())
