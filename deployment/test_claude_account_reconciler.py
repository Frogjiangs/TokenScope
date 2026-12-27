import collections
import datetime as dt
import contextlib
import json
import os
from pathlib import Path
import sqlite3
import tempfile
import unittest
from unittest.mock import patch

from claude_account_reconciler import (
    desktop_rows_since, input_signature, key, pass_once, pending_receipts, stamp)
from claude_desktop_run_evidence import RunEvidence


class ReconcilerTests(unittest.TestCase):
    @staticmethod
    def _messages_db(path):
        with contextlib.closing(sqlite3.connect(path)) as conn, conn:
            conn.executescript("""
                create table cc_messages (message_key text primary key, session_id text not null,
                    observed_at text not null, entrypoint text not null, source_path text not null);
            """)
        return path

    @staticmethod
    def _insert_message(path, name, entrypoint):
        with contextlib.closing(sqlite3.connect(path)) as conn, conn:
            conn.execute("insert into cc_messages values (?,?,?,?,?)",
                         (name, "00000000-0000-4000-8000-000000000001",
                          "2026-12-01T00:00:00.000Z", entrypoint, ""))

    def test_desktop_rows_since_ignores_non_desktop_rows(self):
        with tempfile.TemporaryDirectory() as directory:
            db = self._messages_db(Path(directory) / "claude-code.db")
            self._insert_message(db, "desktop-seed", "claude-desktop")
            self.assertEqual(desktop_rows_since(db, 1), (False, 1))
            self._insert_message(db, "t3-row", "t3-code")
            self.assertEqual(desktop_rows_since(db, 1), (False, 2))

    def test_one_log_read_per_pass_and_reusable_receipt_without_new_activity(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            db = self._messages_db(root / "test.db")
            logs = root / "logs"
            logs.mkdir()
            log = logs / "main.log"
            log.write_text("2026-12-02 10:30:00 [info] Starting app\n", encoding="utf-8")
            self._insert_message(db, "p", "claude-desktop")
            self._insert_message(db, "other", "cli")
            with contextlib.closing(sqlite3.connect(db)) as conn, conn:
                conn.executescript("""
                    create table cc_desktop_message_accounts(message_key text primary key, account_key text not null);
                    create index ix_cc_messages_time on cc_messages(observed_at);
                """)
            original = Path.open
            reads = []
            def count_read(src, *args, **kwargs):
                if src == log:
                    reads.append(src)
                return original(src, *args, **kwargs)
            with patch.object(Path, "open", count_read):
                self.assertEqual(pass_once(db, root, logs, root), (0, 1))
            self.assertEqual(len(reads), 1)
            with contextlib.closing(sqlite3.connect(db)) as conn, conn:
                conn.executemany("insert into cc_desktop_account_evidence values (?,?,?,?,?)",
                    [(name,"a","test","2026-11-30","2026-12-02") for name in ("p","other")])
            self.assertEqual(pass_once(db, root, logs, root), (1, 0))
            self.assertEqual(pass_once(db, root, logs, root), (0, 0))
            with contextlib.closing(sqlite3.connect(db)) as conn:
                self.assertEqual(list(conn.execute("select * from cc_desktop_message_accounts")), [("p","a")])

    def test_no_main_table_rescan_for_previously_assigned_receipts(self):
        import claude_account_reconciler as worker
        with tempfile.TemporaryDirectory() as directory:
            db = self._messages_db(Path(directory) / "test.db")
            with contextlib.closing(sqlite3.connect(db)) as conn, conn:
                conn.execute("create table cc_desktop_message_accounts(message_key text primary key, account_key text)")
                conn.executescript(worker.SCHEMA)
                sql = getattr(worker, "ASSIGN_EVIDENCE", "")
                self.assertIn("cc_desktop_account_evidence", sql)
                plan = [r[-1] for r in conn.execute("explain query plan " + sql)]
                self.assertFalse(any(line.startswith("SCAN m") for line in plan), plan)
                self.assertTrue(any(line.startswith("SEARCH m ") for line in plan), plan)

    def test_repeated_pointer_read_seeks_but_still_checks_the_source_receipt_and_owner(self):
        from claude_account_reconciler import recent_pointer_rows
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            projects = root / "projects"
            projects.mkdir()
            src = projects / "test.jsonl"
            cli = "00000000-0000-4000-8000-000000000001"
            response = "00000000-0000-4000-8000-000000000002"
            other = "00000000-0000-4000-8000-000000000003"
            at = "2026-12-01T00:00:00.000Z"
            def record(mid, rid):
                return (json.dumps(dict(type="assistant", uuid=rid, sessionId=cli, entrypoint="claude-desktop",
                                        message=dict(id=mid), timestamp=at)) + "\n").encode()
            db = self._messages_db(root / "test.db")
            with contextlib.closing(sqlite3.connect(db)) as conn, conn:
                conn.executemany("insert into cc_messages values (?,?,?,?,?)",
                                 [(mid, cli, at, "claude-desktop", str(src)) for mid in ("m","n")])
                cache = {}
                def read(rid=response, owner="a"):
                    rows = list(recent_pointer_rows(conn, root, {(cli,rid):{(owner,"org","host")}}, cache))
                    return [(row[1],row[2]) for row in rows]
                filler = b"{}\n" * 800
                src.write_bytes(filler + record("m",response) + record("n",other))
                # Simulate a settled file without delaying the test. All
                # following edits use the real file clock.
                import time
                with patch.object(time, "time_ns", return_value=time.time_ns() + 3_000_000_000):
                    self.assertEqual(read(), [("m","a")])
                self.assertTrue(cache)
                self.assertEqual(read(owner="b"), [("m","b")])
                self.assertEqual(read(other), [("n","a")])
                conn.execute("delete from cc_messages where message_key='n'")
                self.assertEqual(read(other), [])
                conn.execute("insert into cc_messages values (?,?,?,?,?)", ("n",cli,at,"claude-desktop",str(src)))
                self.assertEqual(read(other), [("n","a")])
                src.write_bytes(record("m",other))
                self.assertEqual(read(other), [("m","a")])
                src.write_bytes(b"no evidence\n")
                self.assertEqual(read(other), [])
                replacement = record("m",other)
                src.write_bytes(b" " * len(replacement))
                self.assertEqual(read(other), [])
                times = src.stat()
                src.write_bytes(replacement)
                os.utime(src, ns=(times.st_atime_ns,times.st_mtime_ns))
                self.assertEqual(read(other), [("m","a")], "same size and restored write time")
                src.write_bytes(b"no evidence\n")
                with src.open("ab") as file:
                    file.write(record("n",other))
                self.assertEqual(read(other), [("n","a")])
                src.unlink()
                self.assertEqual(read(other), [])
                self.assertFalse(cache)

    @unittest.skipUnless(os.name == "nt", "Windows file-time semantics")
    def test_in_place_edit_with_creation_time_in_ctime_and_restored_mtime(self):
        import types
        from claude_account_reconciler import _pointer_lines
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "test.jsonl"
            candidate = b'{"type":"assistant","uuid":"target"}\n'
            path.write_bytes(candidate + b" " * len(candidate))
            before = path.stat()
            original = os.fstat
            hints = {}

            def creation_ctime(fd):
                stat = original(fd)
                return types.SimpleNamespace(st_ino=stat.st_ino, st_dev=stat.st_dev, st_size=stat.st_size,
                    st_ctime_ns=before.st_ctime_ns, st_mtime_ns=stat.st_mtime_ns, st_birthtime_ns=before.st_ctime_ns)

            def read():
                with patch.object(os, "fstat", creation_ctime), path.open("rb") as source:
                    return list(_pointer_lines(source, {b"target"}, hints.get(path), hints, path))

            self.assertEqual(read(), [candidate])
            with path.open("r+b") as file:
                file.seek(len(candidate))
                file.write(candidate)
            os.utime(path, ns=(before.st_atime_ns, before.st_mtime_ns))
            self.assertEqual(read(), [candidate, candidate])

    def test_pointer_miss_on_a_fresh_file_does_not_outlive_a_same_tick_edit(self):
        import claude_account_reconciler as worker
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "test.jsonl"
            match = b'{"type":"assistant","uuid":"target"}\n'
            path.write_bytes(b" " * len(match))
            with path.open("rb") as source:
                same_tick = worker._file_version(source)
            hints = {}

            def read():
                with path.open("rb") as source:
                    return list(worker._pointer_lines(source, {b"target"}, hints.get(path), hints, path))

            with patch.object(worker, "_file_version", return_value=same_tick):
                self.assertEqual(read(), [])
                path.write_bytes(match)
                self.assertEqual(read(), [match])

    def test_pending_rows_reuse_only_the_same_database_snapshot(self):
        from claude_account_reconciler import PendingDesktopRows
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = self._messages_db(root / "test.db")
            self._insert_message(path, "p", "claude-desktop")
            self._insert_message(path, "other", "cli")
            with contextlib.closing(sqlite3.connect(path)) as writer, contextlib.closing(PendingDesktopRows()) as cache:
                writer.executescript("""
                    pragma journal_mode=wal;
                    create table cc_desktop_message_accounts(message_key text primary key, account_key text);
                    create table other_data(value);
                """)
                first = cache.read(path)
                self.assertEqual([row[0] for row in first], ["p"])
                self.assertIs(cache.read(path), first)
                with writer:
                    writer.execute("update cc_messages set entrypoint='claude-desktop' where message_key='other'")
                self.assertEqual([r[0] for r in cache.read(path)], ["p", "other"])
                with writer:
                    writer.execute("insert into cc_desktop_message_accounts values('p','a')")
                self.assertEqual([r[0] for r in cache.read(path)], ["other"])
                with writer:
                    writer.execute("delete from cc_desktop_message_accounts")
                    writer.execute("delete from cc_messages where rowid=1")
                    writer.execute("insert into cc_messages(rowid,message_key,session_id,observed_at,entrypoint,source_path) "
                                   "values(1,'backfilled','s','2026-01-01','claude-desktop','')")
                filled = cache.read(path)
                self.assertEqual([r[0] for r in filled], ["backfilled", "other"])
                with writer:
                    writer.execute("insert into other_data values (3)")
                changed = cache.read(path)
                self.assertIsNot(changed, filled)
                self.assertEqual(changed, filled)
                self.assertEqual(writer.execute("pragma wal_checkpoint(truncate)").fetchone()[0], 0)
                # Reopening after an idle period must not use another connection's counter.
                cache.close()
                self.assertIsNot(cache.read(path), changed)
                other = self._messages_db(root / "other.db")
                self._insert_message(other, "changed", "claude-desktop")
                with contextlib.closing(sqlite3.connect(other)) as db:
                    db.execute("create table cc_desktop_message_accounts(message_key text primary key, account_key text)")
                self.assertEqual([r[0] for r in cache.read(other)], ["changed"])
                with patch.object(PendingDesktopRows, "MAX_BYTES", 1):
                    cache.close()
                    self.assertIsNot(cache.read(path), cache.read(path))
                    self.assertIsNone(cache._db)
                with patch.object(cache, "identity", return_value=(path, 0, 1000)):
                    self.assertEqual(cache.read(path), filled)
                    self.assertIsNone(cache._db)

    def test_pending_limit_accounts_for_ascii_wide_and_legacy_values(self):
        import sys
        from claude_account_reconciler import PendingDesktopRows
        for row in [("m", "s", "time"), ("消息", "test", "time"), (None, b"wide", "at")]:
            rows = [row]
            needed = sys.getsizeof(rows) + sys.getsizeof(row) + sum(map(sys.getsizeof, row))
            with patch.object(PendingDesktopRows, "MAX_BYTES", needed):
                self.assertTrue(PendingDesktopRows._fits(rows))
            with patch.object(PendingDesktopRows, "MAX_BYTES", needed - 1):
                self.assertFalse(PendingDesktopRows._fits(rows))

    def test_pending_snapshot_does_not_label_old_rows_with_a_new_version(self):
        from claude_account_reconciler import PendingDesktopRows
        with tempfile.TemporaryDirectory() as directory:
            path = self._messages_db(Path(directory) / "test.db")
            with contextlib.closing(sqlite3.connect(path)) as writer, contextlib.closing(PendingDesktopRows()) as cache:
                writer.executescript("""
                    pragma journal_mode=wal;
                    create table cc_desktop_message_accounts(message_key text primary key, account_key text);
                    insert into cc_messages values('a','s','2026-12-01','cli','');
                """)
                self.assertEqual(cache.read(path), [])
                with writer:
                    writer.execute("update cc_messages set entrypoint='claude-desktop'")
                committed = []

                def concurrent(sql):
                    if "select m.message_key" in sql:
                        with writer:
                            writer.execute("insert into cc_desktop_message_accounts values('a','owner')")
                        committed.append(True)

                cache._db.set_trace_callback(concurrent)
                self.assertEqual([r[0] for r in cache.read(path)], ["a"])
                cache._db.set_trace_callback(None)
                self.assertEqual(committed, [True])
                self.assertEqual(cache.read(path), [])
                self.assertFalse(cache._db.in_transaction)
                identity = cache.identity(path)
                with self.assertRaises(OSError):
                    cache.read(path, (path, identity[1], identity[2] + 1))
                self.assertIsNone(cache._db)
                self.assertEqual(cache.read(path), [])

    @unittest.skipUnless(os.name == "nt", "The watcher uses Windows process handles")
    def test_watcher_releases_its_connection_when_the_service_exits(self):
        import concurrent.futures
        import subprocess
        import sys
        import time
        from types import SimpleNamespace
        import claude_account_reconciler as worker

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = self._messages_db(root / "test.db")
            self._insert_message(path, "p", "claude-desktop")
            with contextlib.closing(sqlite3.connect(path)) as db:
                db.execute("create table cc_desktop_message_accounts(message_key text primary key, account_key text)")
            endpoint = root / "endpoint.json"
            status = root / "claude-attribution-status.json"
            # Only this disposable process stands in for the dashboard.
            with subprocess.Popen([sys.executable, "-IB", "-c", "import sys; sys.stdin.buffer.read(1)"],
                                  creationflags=subprocess.CREATE_NO_WINDOW, stdin=subprocess.PIPE) as host:
                endpoint.write_text(json.dumps({"processId": host.pid}), encoding="utf8")
                args = SimpleNamespace(endpoint=endpoint, server_pid=host.pid)
                with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
                    running = pool.submit(worker.run_watch, args, path, root, root, root)
                    try:
                        deadline = time.monotonic() + 5
                        while not status.exists() and not running.done() and time.monotonic() < deadline:
                            time.sleep(0.02)
                        info = worker.read_json(status)
                        self.assertEqual(info.get("pendingDesktopRecords"), 1)
                        self.assertEqual(info["nextCheckSeconds"], worker.ACTIVE_SLEEP_SECONDS)
                    finally:
                        host.stdin.close()
                        host.wait(timeout=3)
                    running.result(timeout=3)
            path.rename(root / "released.db")

    def test_cached_pending_still_checks_late_desktop_evidence(self):
        import claude_account_reconciler as worker
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = self._messages_db(root / "test.db")
            self._insert_message(path, "p", "claude-desktop")
            with contextlib.closing(sqlite3.connect(path)) as db:
                db.execute("create table cc_desktop_message_accounts(message_key text primary key, account_key text)")
            start = dt.datetime(2026, 11, 30, tzinfo=dt.timezone.utc)
            evidence = RunEvidence("00000000-0000-4000-8000-000000000001", "acc", start,
                                   start + dt.timedelta(days=2), "test")
            with contextlib.closing(worker.PendingDesktopRows()) as cache, \
                    patch.object(worker, "read_run_evidence", side_effect=[[], [evidence]]) as runs:
                self.assertEqual(pass_once(path, root, root, root, pending_cache=cache), (0, 1))
                self.assertEqual(pass_once(path, root, root, root, pending_cache=cache), (1, 0))
                self.assertEqual(pass_once(path, root, root, root, pending_cache=cache), (0, 0))
                self.assertEqual(runs.call_count, 2)
                self.assertEqual(cache.hits, 1)

    def test_desktop_rows_since_reports_new_desktop_row(self):
        with tempfile.TemporaryDirectory() as directory:
            db = self._messages_db(Path(directory) / "claude-code.db")
            self._insert_message(db, "desktop-seed", "claude-desktop")
            self._insert_message(db, "desktop-new", "claude-desktop")
            self.assertEqual(desktop_rows_since(db, 1), (True, 2))

    def test_desktop_rows_since_reports_unchanged_without_inserts(self):
        with tempfile.TemporaryDirectory() as directory:
            db = self._messages_db(Path(directory) / "claude-code.db")
            self._insert_message(db, "desktop-seed", "claude-desktop")
            self.assertEqual(desktop_rows_since(db, 1), (False, 1))
            self.assertEqual(desktop_rows_since(db, 1), (False, 1))

    def test_desktop_rows_since_reports_changed_for_ahead_rowid(self):
        with tempfile.TemporaryDirectory() as directory:
            db = self._messages_db(Path(directory) / "claude-code.db")
            self._insert_message(db, "desktop-seed", "claude-desktop")
            self._insert_message(db, "desktop-second", "claude-desktop")
            self.assertEqual(desktop_rows_since(db, 10), (True, 2))

    def test_desktop_rows_since_fails_open_on_unreadable_database(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.assertTrue(desktop_rows_since(root / "missing.db", 7)[0])
            broken = root / "not-a-database.db"
            broken.write_bytes(b"not a database")
            self.assertTrue(desktop_rows_since(broken, 7)[0])

    def test_input_signature_ignores_database_and_tracks_all_file_inputs(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            desktop, logs, claude = root / "desktop", root / "logs", root / "claude"
            sidecars = desktop / "profile" / "claude-code-sessions" / "u" / "o"
            sidecars.mkdir(parents=True)
            logs.mkdir()
            (claude / "sessions").mkdir(parents=True)
            db = root / "claude-code.db"
            db.write_bytes(b"db")
            wal = root / "claude-code.db-wal"
            wal.write_bytes(b"wal")
            log = logs / "main.log"
            log.write_text("first\n", encoding="utf-8")
            sidecar = sidecars / "session.json"
            sidecar.write_text("{}", encoding="utf-8")
            session = claude / "sessions" / "s.json"
            session.write_text("{}", encoding="utf-8")
            first = input_signature(db, desktop, logs, claude)
            with db.open("ab") as stream:
                stream.write(b"more database bytes")
            with wal.open("ab") as stream:
                stream.write(b"more wal bytes")
            os.utime(db, (1_700_000_000, 1_700_000_000))
            os.utime(wal, (1_700_000_000, 1_700_000_000))
            self.assertEqual(first, input_signature(db, desktop, logs, claude))
            with log.open("a", encoding="utf-8") as stream:
                stream.write("second line\n")
            after_log = input_signature(db, desktop, logs, claude)
            self.assertNotEqual(first, after_log)
            sidecar.write_text('{"changed": true}', encoding="utf-8")
            after_sidecar = input_signature(db, desktop, logs, claude)
            self.assertNotEqual(after_log, after_sidecar)
            session.write_text('{"changed": true}', encoding="utf-8")
            self.assertNotEqual(after_sidecar, input_signature(db, desktop, logs, claude))

    def test_input_signature_changes_only_when_an_input_changes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            desktop, logs, claude = root / "desktop", root / "logs", root / "claude"
            (desktop / "profile" / "claude-code-sessions" / "u" / "o").mkdir(parents=True)
            logs.mkdir()
            (claude / "sessions").mkdir(parents=True)
            db = root / "claude-code.db"
            db.write_bytes(b"db")
            log = logs / "main.log"
            log.write_text("first\n", encoding="utf-8")
            unrelated = logs / "renderer.log"
            first = input_signature(db, desktop, logs, claude)
            self.assertEqual(first, input_signature(db, desktop, logs, claude))
            unrelated.write_text("not an input", encoding="utf-8")
            self.assertEqual(first, input_signature(db, desktop, logs, claude))
            with log.open("a", encoding="utf-8") as stream:
                stream.write("second line\n")
            appended = input_signature(db, desktop, logs, claude)
            self.assertNotEqual(first, appended)
            (desktop / "profile" / "claude-code-sessions" / "u" / "o" / "s.json").write_text("{}", encoding="utf-8")
            self.assertNotEqual(appended, input_signature(db, desktop, logs, claude))

    def test_switch_keeps_the_two_uses_of_one_cli_session_separate(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            desktop, logs, claude = root / "desktop", root / "logs", root / "claude"
            logs.mkdir()
            a = "00000000-0000-4000-8000-000000000001"
            b = "00000000-0000-4000-8000-000000000002"
            org_a = "00000000-0000-4000-8000-000000000003"
            org_b = "00000000-0000-4000-8000-000000000004"
            cli = "00000000-0000-4000-8000-000000000005"
            host = "local_00000000-0000-4000-8000-000000000006"
            for user, org in ((a, org_a), (b, org_b)):
                path = desktop / "profile" / "claude-code-sessions" / user / org
                path.mkdir(parents=True)
                (path / "session.json").write_text(json.dumps({"sessionId": host, "cliSessionId": cli}), encoding="utf-8")

            db = root / "claude-code.db"
            offset = dt.timezone(-dt.timedelta(hours=5))
            start = dt.datetime(2026, 11, 20, 2, tzinfo=offset)
            with contextlib.closing(sqlite3.connect(db)) as conn, conn:
                conn.executescript("""
                    create table cc_messages (message_key text primary key, session_id text not null,
                        observed_at text not null, entrypoint text not null, source_path text not null);
                    create table cc_desktop_message_accounts (message_key text primary key, account_key text not null);
                """)
                conn.executemany("insert into cc_messages values (?,?,?,?,?)", [
                    ("a-opening", cli, stamp(start + dt.timedelta(seconds=6)), "claude-desktop", ""),
                    ("same-map-second", cli, stamp(start + dt.timedelta(seconds=8, milliseconds=500)), "claude-desktop", ""),
                    ("switch-second", cli, stamp(start + dt.timedelta(seconds=10, milliseconds=500)), "claude-desktop", ""),
                    ("b-open", cli, stamp(start + dt.timedelta(seconds=17)), "claude-desktop", ""),
                    ("unsupported-tail", cli, stamp(start + dt.timedelta(seconds=51)), "claude-desktop", ""),
                ])

            log = logs / "main.log"
            def record(seconds, msg):
                time = (start + dt.timedelta(seconds=seconds)).strftime("%Y-%m-%d %H:%M:%S")
                return f"{time} [info] {msg}\n"
            log.write_text("".join([
                record(0, f"[account] Login-state transition (loggedOut: true → false, uuid: <none> → {a}), clearing oauth cache"),
                record(1, f"[sessions-bridge] identity reevaluate: <none> → {org_a}:{a}"),
                record(4, f"[CCD] Session {host} warmed successfully in 100ms"),
                record(4, f"Mapping internal session {host} to CLI session {cli}"),
                record(8, f"Mapping internal session {host} to CLI session {cli}"),
                record(10, f"[account] Login-state transition (loggedOut: false → true, uuid: {a} → <none>), clearing oauth cache"),
                record(12, f"[account] Login-state transition (loggedOut: true → false, uuid: {a} → {b}), clearing oauth cache"),
                record(13, f"[sessions-bridge] identity reevaluate: <none> → {org_b}:{b}"),
                record(15, f"[CCD] Session {host} warmed successfully in 100ms"),
                record(15, f"Mapping internal session {host} to CLI session {cli}"),
            ]), encoding="utf-8")
            self.assertEqual(pass_once(db, desktop, logs, claude), (2, 3))
            with log.open("a", encoding="utf-8") as out:
                out.write(record(50, f"[CCD] CLI process job of session {host}: ended 0"))
            self.assertEqual(pass_once(db, desktop, logs, claude), (1, 2))
            self.assertEqual(pass_once(db, desktop, logs, claude), (0, 2))
            with contextlib.closing(sqlite3.connect(db)) as conn:
                self.assertEqual(dict(conn.execute("select * from cc_desktop_message_accounts")), {
                    "a-opening": key(a), "same-map-second": key(a), "b-open": key(b)
                })
                self.assertEqual(conn.execute("select count(*) from cc_messages").fetchone()[0], 5)

    def test_observed_open_run_ends_at_the_same_process_last_line(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            desktop, logs, claude = root / "desktop", root / "logs", root / "claude"
            logs.mkdir()
            a = "00000000-0000-4000-8000-000000000011"
            org_a = "00000000-0000-4000-8000-000000000013"
            cli = "00000000-0000-4000-8000-000000000015"
            host = "local_00000000-0000-4000-8000-000000000016"
            path = desktop / "profile" / "claude-code-sessions" / a / org_a
            path.mkdir(parents=True)
            (path / "session.json").write_text(json.dumps({"sessionId": host, "cliSessionId": cli}), encoding="utf-8")
            db = root / "claude-code.db"
            offset = dt.timezone(-dt.timedelta(hours=5))
            start = dt.datetime(2026, 11, 26, 2, tzinfo=offset)

            def at(seconds):
                return stamp(start + dt.timedelta(seconds=seconds))

            with contextlib.closing(sqlite3.connect(db)) as conn, conn:
                conn.executescript("""
                    create table cc_messages (message_key text primary key, session_id text not null,
                        observed_at text not null, entrypoint text not null, source_path text not null);
                    create table cc_desktop_message_accounts (message_key text primary key, account_key text not null);
                """)
                conn.executemany("insert into cc_messages values (?,?,?,?,?)", [
                    ("before-anchor", cli, at(3), "claude-desktop", ""),
                    ("open-run", cli, at(30), "claude-desktop", ""),
                    ("open-run-late", cli, at(590), "claude-desktop", ""),
                    ("after-last-line", cli, at(700), "claude-desktop", ""),
                    ("across-silence", cli, at(1300), "claude-desktop", ""),
                    ("after-restart", cli, at(2010), "claude-desktop", ""),
                    ("not-desktop", cli, at(40), "cli", ""),
                ])

            def record(seconds, msg):
                time = (start + dt.timedelta(seconds=seconds)).strftime("%Y-%m-%d %H:%M:%S")
                return f"{time} [info] {msg}\n"

            lines = [
                record(0, f"[account] Login-state transition (loggedOut: true → false, uuid: <none> → {a}), clearing oauth cache"),
                record(1, f"[sessions-bridge] identity reevaluate: <none> → {org_a}:{a}"),
                record(4, f"[CCD] Session {host} warmed successfully in 100ms"),
                record(4, f"Mapping internal session {host} to CLI session {cli}"),
            ]
            lines += [record(second, "[process-memory] trigger=interval tree_rss_sum=1MB")
                      for second in range(60, 601, 60)]
            # A 15-minute silence, then more lines; then the app restarts.
            lines += [record(1500, "[process-memory] trigger=interval tree_rss_sum=1MB"),
                      record(2000, "Starting app {"),
                      record(2060, "[process-memory] trigger=interval tree_rss_sum=1MB")]
            (logs / "main.log").write_text("".join(lines), encoding="utf-8")
            assigned, pending = pass_once(db, desktop, logs, claude)
            with contextlib.closing(sqlite3.connect(db)) as conn:
                owners = dict(conn.execute("select * from cc_desktop_message_accounts"))
                sources = {row[0] for row in conn.execute("select source from cc_desktop_account_evidence")}
            self.assertEqual(owners, {"open-run": key(a), "open-run-late": key(a)})
            self.assertEqual(sources, {"desktop-auth-context-observed-v1"})
            self.assertEqual((assigned, pending), (2, 4))

    def test_observed_run_needs_a_start_after_the_sign_in(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            desktop, logs, claude = root / "desktop", root / "logs", root / "claude"
            logs.mkdir()
            a = "00000000-0000-4000-8000-000000000021"
            b = "00000000-0000-4000-8000-000000000022"
            org_a = "00000000-0000-4000-8000-000000000023"
            org_b = "00000000-0000-4000-8000-000000000024"
            cli = "00000000-0000-4000-8000-000000000025"
            host = "local_00000000-0000-4000-8000-000000000026"
            for user, org in ((a, org_a), (b, org_b)):
                path = desktop / "profile" / "claude-code-sessions" / user / org
                path.mkdir(parents=True)
                (path / "session.json").write_text(json.dumps({"sessionId": host, "cliSessionId": cli}), encoding="utf-8")
            db = root / "claude-code.db"
            offset = dt.timezone(-dt.timedelta(hours=5))
            start = dt.datetime(2026, 11, 23, 6, tzinfo=offset)

            def at(seconds):
                return stamp(start + dt.timedelta(seconds=seconds))

            with contextlib.closing(sqlite3.connect(db)) as conn, conn:
                conn.executescript("""
                    create table cc_messages (message_key text primary key, session_id text not null,
                        observed_at text not null, entrypoint text not null, source_path text not null);
                    create table cc_desktop_message_accounts (message_key text primary key, account_key text not null);
                """)
                conn.executemany("insert into cc_messages values (?,?,?,?,?)", [
                    ("process-from-earlier-sign-in", cli, at(20), "claude-desktop", ""),
                    ("after-app-restart", cli, at(130), "claude-desktop", ""),
                ])

            def record(seconds, msg):
                time = (start + dt.timedelta(seconds=seconds)).strftime("%Y-%m-%d %H:%M:%S")
                return f"{time} [info] {msg}\n"

            lines = [
                record(-120, f"[account] Login-state transition (loggedOut: true → false, uuid: <none> → {a}), clearing oauth cache"),
                record(-119, f"[sessions-bridge] identity reevaluate: <none> → {org_a}:{a}"),
                record(-100, f"[CCD] Session {host} warmed successfully in 100ms"),
                record(-100, f"Mapping internal session {host} to CLI session {cli}"),
                record(-60, "[process-memory] trigger=interval tree_rss_sum=1MB"),
                # Account switch while the CLI process started under a is alive.
                record(0, f"[account] Login-state transition (loggedOut: false → false, uuid: {a} → {b}), clearing oauth cache"),
                record(1, f"[sessions-bridge] identity reevaluate: {org_a}:{a} → {org_b}:{b}"),
                record(10, f"Mapping internal session {host} to CLI session {cli}"),
                record(60, "[process-memory] trigger=interval tree_rss_sum=1MB"),
                record(100, "Starting app {"),
                record(110, f"Mapping internal session {host} to CLI session {cli}"),
                record(160, "[process-memory] trigger=interval tree_rss_sum=1MB"),
                record(220, "[process-memory] trigger=interval tree_rss_sum=1MB"),
            ]
            (logs / "main.log").write_text("".join(lines), encoding="utf-8")
            pass_once(db, desktop, logs, claude)
            with contextlib.closing(sqlite3.connect(db)) as conn:
                owners = dict(conn.execute("select * from cc_desktop_message_accounts"))
            # The response right after the switch may come from the process
            # started under a: unassigned. After the app restarted, every CLI
            # process is new and runs under b.
            self.assertEqual(owners, {"after-app-restart": key(b)})

    def test_repeated_irrelevant_pending_records_add_no_keys_or_receipts(self):
        exact = collections.defaultdict(list)
        runs = collections.defaultdict(list)
        observed = collections.defaultdict(list)
        at = dt.datetime(2026, 12, 1, 10, tzinfo=dt.timezone.utc)
        known = RunEvidence("known-session", "acct-a", at, at + dt.timedelta(seconds=1), "run")
        exact["known-message"].append(known)
        runs["known-session"].append(known)
        observed["known-session"].append(known)
        keys_before = (set(exact), set(runs), set(observed))
        when = stamp(at)
        pending = [(f"irrelevant-{i}", f"irrelevant-session-{i}", when) for i in range(1000)]
        for _ in range(2):
            self.assertEqual(pending_receipts(pending, exact, runs, observed), [])
            self.assertEqual((set(exact), set(runs), set(observed)), keys_before)
        # Rows without any candidate skip timestamp parsing as well.
        poison = [("no-evidence", "no-evidence-session", "not-a-time")]
        self.assertEqual(pending_receipts(poison, exact, runs, observed), [])
        self.assertEqual((set(exact), set(runs), set(observed)), keys_before)
        self.assertEqual(list(exact["known-message"]), [known])
        self.assertEqual(list(runs["known-session"]), [known])
        self.assertEqual(list(observed["known-session"]), [known])

    def test_receipts_keep_priority_conflicts_boundaries_and_late_evidence(self):
        exact = collections.defaultdict(list)
        runs = collections.defaultdict(list)
        observed = collections.defaultdict(list)
        at = dt.datetime(2026, 12, 1, 10, 10, tzinfo=dt.timezone.utc)
        now = stamp(at)
        end = stamp(at + dt.timedelta(seconds=1))

        def run(session, account, start, stop, source):
            return RunEvidence(session, account, start, stop, source)

        # Exact anchor is preferred over weak observed evidence of the same account.
        exact["exact"].append(run("s-exact", "acct-a", at, at + dt.timedelta(milliseconds=1),
                                  "desktop-response-anchor"))
        observed["s-exact"].append(run("s-exact", "acct-a", at, at + dt.timedelta(milliseconds=500),
                                       "observed"))
        # Strong closed run wins over a shorter weak observed run of the same account.
        runs["s-strong"].append(run("s-strong", "acct-a", at - dt.timedelta(seconds=2),
                                    at + dt.timedelta(seconds=2), "closed-run"))
        observed["s-strong"].append(run("s-strong", "acct-a", at - dt.timedelta(milliseconds=10),
                                        at + dt.timedelta(milliseconds=10), "observed"))
        # Weak observed evidence fills in when no strong evidence covers the message.
        observed["s-weak"].append(run("s-weak", "acct-a", at, at + dt.timedelta(seconds=1), "observed"))
        # Time window: start inclusive, end exclusive.
        runs["s-window"].append(run("s-window", "acct-a", at, at + dt.timedelta(seconds=1), "window"))
        # Disagreement between strong and weak, or between exact and observed, assigns nothing.
        exact["conflict-exact"].append(run("s-conflict", "acct-a", at, at + dt.timedelta(milliseconds=1),
                                           "desktop-response-anchor"))
        observed["s-conflict"].append(run("s-conflict", "acct-b", at, at + dt.timedelta(seconds=1), "observed"))
        runs["s-conflict2"].append(run("s-conflict2", "acct-a", at, at + dt.timedelta(seconds=1), "run"))
        observed["s-conflict2"].append(run("s-conflict2", "acct-b", at, at + dt.timedelta(seconds=1), "observed"))

        pending = [
            ("exact", "s-exact", now),
            ("strong", "s-strong", now),
            ("weak", "s-weak", now),
            ("at-start", "s-window", now),
            ("at-end", "s-window", end),
            ("conflict-exact", "s-conflict", now),
            ("conflict-strong", "s-conflict2", now),
            ("missing", "s-missing", now),
        ]
        self.assertEqual(pending_receipts(pending, exact, runs, observed), [
            ("exact", "acct-a", "desktop-response-anchor", now, stamp(at + dt.timedelta(milliseconds=1))),
            ("strong", "acct-a", "closed-run", stamp(at - dt.timedelta(seconds=2)),
             stamp(at + dt.timedelta(seconds=2))),
            ("weak", "acct-a", "observed", now, end),
            ("at-start", "acct-a", "window", now, end),
        ])
        self.assertNotIn("missing", exact)
        self.assertNotIn("s-missing", runs)
        self.assertNotIn("s-missing", observed)

        # A skipped row is not remembered: late-arriving evidence still assigns it.
        late = [("late", "s-late", now)]
        self.assertEqual(pending_receipts(late, exact, runs, observed), [])
        self.assertNotIn("late", exact)
        self.assertNotIn("s-late", runs)
        self.assertNotIn("s-late", observed)
        observed["s-late"].append(run("s-late", "acct-b", at, at + dt.timedelta(seconds=1), "observed"))
        self.assertEqual(pending_receipts(late, exact, runs, observed),
                         [("late", "acct-b", "observed", now, end)])


class PendingGuardTests(unittest.TestCase):
    """Whatever was carried over a commit equals a fresh read of the whole table."""

    COLUMNS = "message_key,session_id,observed_at,entrypoint,source_path) values "
    ADD = "insert into cc_messages(" + COLUMNS
    REPLACE = "insert or replace into cc_messages(" + COLUMNS
    NUMBERED = "insert or replace into cc_messages(rowid," + COLUMNS
    SESSION = "00000000-0000-4000-8000-000000000001"

    @classmethod
    def _row(cls, mid, entry="claude-desktop", number=None):
        first = "" if number is None else f"{number},"
        return f"({first}'{mid}','{cls.SESSION}','2026-12-01T00:00:00.000Z','{entry}','f')"

    @staticmethod
    def _full(worker, path):
        with contextlib.closing(sqlite3.connect(path)) as db:
            return list(db.execute(worker.PENDING_DESKTOP))

    @contextlib.contextmanager
    def _ledger(self, guarded=True):
        """Rows a1 b2 c3 d4, c already linked, and an outside writer with SQLite's defaults."""
        import claude_account_reconciler as worker
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "test.db"
            with contextlib.closing(sqlite3.connect(path, isolation_level=None)) as writer, \
                    contextlib.closing(worker.PendingDesktopRows()) as cache:
                writer.executescript("""
                    pragma journal_mode=wal;
                    create table cc_meta(key text primary key, value text not null);
                    create table cc_messages(message_key text primary key, session_id text not null,
                        observed_at text not null, entrypoint text, source_path text not null,
                        output_tokens integer not null default 0, cost_usd real);
                    create table cc_desktop_message_accounts(message_key text primary key, account_key text not null);
                    create table cc_record_uuids(uuid text primary key, message_key text);
                    create table cc_quota_readings(value);
                """)
                writer.execute(self.ADD + ",".join(
                    [self._row("a"), self._row("b", "cli"), self._row("c"), self._row("d")]))
                writer.execute("insert into cc_desktop_message_accounts values('c','x')")
                if guarded:
                    worker.guard_appends(writer)
                yield worker, path, writer, cache

    def test_unrelated_commits_and_appends_do_not_scan_the_ledger_again(self):
        with self._ledger() as (worker, path, writer, cache):
            first = cache.read(path)
            self.assertEqual([row[0] for row in first], ["a", "d"])
            scans = []
            cache._db.set_trace_callback(
                lambda sql: scans.append(sql) if "select m.message_key" in sql and "m.rowid>" not in sql else None)
            for sql in ("insert into cc_quota_readings values(1)",
                        "insert into cc_record_uuids values('u','a')",
                        self.ADD + self._row("e", "cli"),
                        self.ADD + self._row("a") + " on conflict(message_key) do update set output_tokens=7",
                        "update cc_messages set cost_usd=1.5"):
                writer.execute(sql)
                self.assertIs(cache.read(path), first, sql)
            writer.execute(self.ADD + self._row("f"))
            self.assertEqual([row[0] for row in cache.read(path)], ["a", "d", "f"])
            writer.execute("insert into cc_desktop_message_accounts values('a','x')")
            self.assertEqual(cache.read(path), self._full(worker, path))
            self.assertEqual([row[0] for row in cache.read(path)], ["d", "f"])
            self.assertEqual((scans, cache.hits, cache.scans, cache.drift), ([], 8, 1, 0))

    def test_every_change_other_than_an_append_equals_a_full_read(self):
        with self._ledger() as (worker, path, writer, cache):
            links = "cc_desktop_message_accounts"
            guard = "cc_append_cc_messages_AFTER_UPDATE"
            for what, sql in (
                ("entrypoint corrected", "update cc_messages set entrypoint='claude-desktop' where message_key='b'"),
                ("session corrected", "update cc_messages set session_id='other' where message_key='a'"),
                ("number below the first row", self.NUMBERED + self._row("e", number=-7)),
                ("the number a BEFORE trigger cannot tell apart", self.NUMBERED + self._row("g", number=-1)),
                ("same key replaced by another client", self.REPLACE + self._row("a", "cli")),
                # b moves to row 6 and is overwritten there before the next read.
                ("replaced row overwritten in turn", self.REPLACE + self._row("b", "cli") + ";"
                 + self.NUMBERED + self._row("h", "cli", 6)),
                # The last row moves down into a gap, so its number is assigned again.
                ("last key moved below, number reused", self.NUMBERED + self._row("h", "cli", 2) + ";"
                 + self.ADD + self._row("i") + "," + self._row("j")),
                ("key taken over by an update",
                 "update or replace cc_messages set message_key='d' where message_key='a'"),
                ("deleted last row, number reused",
                 "delete from cc_messages where message_key='j';" + self.ADD + self._row("k")),
                ("links withdrawn", f"delete from {links}"),
                ("links appended", f"insert into {links} values('e','x'),('g','x')"),
                ("link moved to another message", f"update {links} set message_key='c' where message_key='e'"),
                ("link replaced by its number", f"insert or replace into {links}(rowid,message_key,account_key) "
                                                "values(2,'k','x')"),
                ("guard missing during the change", f"drop trigger {guard};"
                 "update cc_messages set observed_at='0' where message_key='i';" + worker.APPEND_GUARDS[guard]),
                ("guard of the same name with another body", f"drop trigger {guard};create trigger {guard} "
                 "after update on cc_messages begin select 1; end;"
                 "update cc_messages set observed_at='1' where message_key='i'"),
                ("epoch lost", "delete from cc_meta;update cc_messages set entrypoint='cli' where message_key='i'"),
            ):
                with self.subTest(what):
                    before = cache.read(path)
                    writer.executescript(sql)
                    full = self._full(worker, path)
                    self.assertNotEqual(full, before, "the case must change the pending rows")
                    self.assertEqual(cache.read(path), full)

            worker.guard_appends(writer)
            repaired = cache.read(path)
            writer.execute("insert into cc_quota_readings values(1)")
            self.assertIs(cache.read(path), repaired)
            for sql in ("begin;delete from cc_messages;rollback", "vacuum", self.ADD + self._row("l"),
                        "drop table cc_meta"):
                writer.executescript(sql)
                self.assertEqual(cache.read(path), self._full(worker, path), sql)
            worker.guard_appends(writer)
            self.assertEqual(cache.read(path), self._full(worker, path), "nowhere to keep the epoch")
            self.assertEqual(cache.drift, 0)

    def test_automatic_rowids_can_wrap_between_two_reads(self):
        with self._ledger() as (worker, path, writer, cache):
            writer.execute(self.NUMBERED + self._row("top", "cli", 2**63 - 2))
            cache.read(path)
            writer.execute(self.ADD + self._row("limit", "cli") + "," + self._row("below"))
            self.assertEqual(cache.read(path), self._full(worker, path))

    @unittest.skipUnless(hasattr(sqlite3.Connection, "setconfig"), "needs Python 3.12")
    def test_forced_check_revalidates_a_cached_version_without_another_commit(self):
        with self._ledger() as (worker, path, writer, cache):
            cache.read(path)
            writer.setconfig(sqlite3.SQLITE_DBCONFIG_ENABLE_TRIGGER, False)
            writer.execute("update cc_messages set entrypoint='cli' where message_key='a'")
            cache.read(path)
            with patch.object(worker, "FORCED_PASS_SECONDS", 0):
                self.assertEqual(cache.read(path), self._full(worker, path))
            self.assertEqual(cache.drift, 1)
            self.assertGreaterEqual(cache.scans, 2)

    def test_bulk_cli_import_does_not_materialize_all_message_keys(self):
        with self._ledger() as (worker, path, writer, cache):
            cache.read(path)
            writer.execute("""
                with recursive seq(n) as (select 1 union all select n+1 from seq where n<5000)
                insert into cc_messages(message_key,session_id,observed_at,entrypoint,source_path)
                select 'm'||n,'s','2026-12-01T00:00:00Z','cli','f' from seq
            """)
            self.assertEqual(cache.read(path), self._full(worker, path))
            self.assertEqual(cache.hits, 0)

    def test_guards_add_no_bytes_to_ordinary_ingestion(self):
        written = []
        for guarded in (False, True):
            with self._ledger(guarded) as (worker, path, writer, _):
                def epoch():
                    return writer.execute("select value from cc_meta where key=?", (worker.APPEND_EPOCH,)).fetchone()

                writer.execute("pragma wal_autocheckpoint=0").fetchone()
                writer.execute("pragma wal_checkpoint(truncate)").fetchone()
                before = epoch()
                self.assertEqual(before is not None, guarded)
                for i in range(24):
                    row = self.ADD + self._row(f"n{i}", ("claude-desktop", "cli")[i % 2])
                    writer.executescript(f"""
                        begin; {row}; insert into cc_record_uuids values('u{i}','n{i}'); commit;
                        {row} on conflict(message_key) do update set output_tokens={i + 1}, cost_usd=1;
                        insert or ignore into cc_desktop_message_accounts values('n{i}','x');
                    """)
                self.assertEqual(epoch(), before)
                written.append(os.path.getsize(f"{path}-wal"))
        self.assertEqual(written[0], written[1])

    @unittest.skipUnless(hasattr(sqlite3.Connection, "setconfig"), "needs Python 3.12")
    def test_half_hourly_scan_finds_a_write_hidden_from_the_guards(self):
        with self._ledger() as (worker, path, writer, cache):
            cache.read(path)
            writer.setconfig(sqlite3.SQLITE_DBCONFIG_ENABLE_TRIGGER, False)
            writer.execute("update cc_messages set entrypoint='claude-desktop' where message_key='b'")
            self.assertNotEqual(cache.read(path), self._full(worker, path), "outside the proof by definition")
            with patch.object(worker, "FORCED_PASS_SECONDS", 0):
                writer.execute("insert into cc_quota_readings values(1)")
                self.assertEqual(cache.read(path), self._full(worker, path))
            self.assertEqual(cache.drift, 1)
            writer.execute("update cc_messages set entrypoint='cli' where message_key='b'")
            self.assertEqual(cache.read(path), self._full(worker, path), "the guards are no longer relied on")

    def test_pass_follows_other_commits_and_its_own_assignment(self):
        with self._ledger(guarded=False) as (worker, path, writer, cache):
            root = path.parent
            start = dt.datetime(2026, 11, 30, tzinfo=dt.timezone.utc)
            evidence = RunEvidence(self.SESSION, "acc", start, start + dt.timedelta(days=2), "test")
            with patch.object(worker, "read_run_evidence", side_effect=[[], [evidence], []]) as runs:
                self.assertEqual(pass_once(path, root, root, root, pending_cache=cache), (0, 2))
                writer.execute("insert into cc_quota_readings values(1)")
                self.assertEqual(pass_once(path, root, root, root, pending_cache=cache), (2, 0))
                writer.execute(self.ADD + self._row("later"))
                self.assertEqual(pass_once(path, root, root, root, pending_cache=cache), (0, 1))
            self.assertEqual((runs.call_count, cache.hits, cache.drift), (3, 2, 0))

    @unittest.skipUnless(os.name == "nt", "run_watch locks with msvcrt")
    def test_rows_stay_through_one_idle_minute_and_leave_after_the_second(self):
        import io
        from types import SimpleNamespace

        with self._ledger() as (worker, path, _, cache):
            root = path.parent
            endpoint = root / "endpoint.json"
            endpoint.write_text(json.dumps({"processId": 4242}), encoding="utf-8")
            waits = []

            def wait_for_service(pid, seconds):
                waits.append((seconds, cache._rows is not None))
                return len(waits) < 6

            with patch.object(worker, "process_alive", wait_for_service), \
                    patch.object(worker, "PendingDesktopRows", lambda: cache), \
                    contextlib.redirect_stdout(io.StringIO()):
                worker.run_watch(SimpleNamespace(server_pid=4242, endpoint=endpoint), path, root, root, root)
            self.assertEqual(waits, [(0, False), (8, True), (16, True), (32, True), (60, True), (60, False)])


if __name__ == "__main__":
    unittest.main()
