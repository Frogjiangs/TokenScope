"""Reused Desktop log pages: old/new equivalence, page changes and recovery.

``_original_events`` is the 12bb460 reader verbatim. Whatever a pass reuses,
it must return exactly what that reader returns for every ``now``.
"""

import collections
import contextlib
import dataclasses
import datetime as dt
import gc
import io
import itertools
import json
import os
from pathlib import Path
import re
import sqlite3
import tempfile
import time
import tracemalloc
import types
import unittest
from unittest.mock import patch

import claude_account_reconciler as worker
import claude_desktop_run_evidence as ev

UTC = dt.timezone.utc
EST = dt.timezone(-dt.timedelta(hours=5))
BASE = dt.datetime(2026, 12, 2, 10, 0, tzinfo=EST)
EARLIEST = dt.datetime.min.replace(tzinfo=UTC)
A = "00000000-0000-4000-8000-0000000000a1"
B = "00000000-0000-4000-8000-0000000000b1"
ORG_A = "00000000-0000-4000-8000-0000000000a2"
ORG_B = "00000000-0000-4000-8000-0000000000b2"
CLI = "00000000-0000-4000-8000-0000000000c1"
CLI2 = "00000000-0000-4000-8000-0000000000c2"
HOST = "local_00000000-0000-4000-8000-0000000000d1"
HOST2 = "local_00000000-0000-4000-8000-0000000000d2"
KINDS = {"login", "principal", "bridge", "ready", "end", "map"}
KEYLIKE = re.compile(r"[0-9a-f]{64}|(?:local_)?[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")


def _original_events(log_root, now, process=None):
    """claude_desktop_run_evidence._events at 12bb460, verbatim."""
    result = set()
    for file in sorted(log_root.glob("main*.log")):
        with file.open(encoding="utf-8-sig", errors="replace") as lines:
            for line in lines:
                stamp = ev.STAMP.match(line)
                if not stamp:
                    continue
                try:
                    wall = dt.datetime.fromisoformat(stamp[1])
                    low = wall.replace(tzinfo=ev.HOST_ZONE, fold=0)
                    high = wall.replace(tzinfo=ev.HOST_ZONE, fold=1)
                    if low.utcoffset() != high.utcoffset():
                        continue
                    at = low.astimezone(UTC)
                except ValueError:
                    continue
                if at > now:
                    continue
                if process is not None:
                    instants, starts, quits = process
                    instants.add(at)
                    if ev.APP_START.search(line):
                        starts.add(at)
                    if ev.APP_QUIT.search(line):
                        quits.add(at)
                if match := ev.LOGIN.search(line):
                    ids = re.findall(ev.UUID, line[match.end():].split("),", 1)[0])
                    account = ev._canonical(ids[-1]) if ids and match[2] == "false" else None
                    result.add(ev._Event(at, "login", (ev._key(account),) if account else ()))
                if match := ev.IDENTITY.search(line):
                    result.add(ev._Event(at, "principal", (ev._key(match[1].lower()), ev._key(match[2].lower()))))
                if ev.BRIDGE in line:
                    state = line.split(ev.BRIDGE, 1)[1].strip()
                    pairs = ev.PAIR.findall(state)
                    value = ((ev._key(pairs[-1][1].lower()), ev._key(pairs[-1][0].lower()))
                             if pairs and not state.endswith("<none>") else ())
                    result.add(ev._Event(at, "bridge", value))
                if match := ev.READY.search(line) or ev.WARM.search(line):
                    result.add(ev._Event(at, "ready", (match[1].lower(),)))
                if match := ev.END.search(line):
                    result.add(ev._Event(at, "end", ((match[1] or match[2]).lower(),)))
                if match := ev.MAPPING.search(line):
                    result.add(ev._Event(at, "map", (match[1].lower(), match[2].lower())))
    return sorted(result, key=lambda event: (event.at, event.kind, event.value))


def _original_snapshot(log_root, desktop_root, now):
    """read_desktop_snapshot at 12bb460."""
    now = ev._utc(now)
    process = (set(), set(), set())
    events = _original_events(Path(log_root), now, process)
    return ev.DesktopSnapshot(events, ev._auth(events, now), ev._sidecars(Path(desktop_root)),
                              (sorted(process[0]), sorted(process[1]), sorted(process[2])))


def when(seconds):
    return BASE + dt.timedelta(seconds=seconds)


def entry(seconds, message, bracket=False):
    wall = when(seconds).strftime("%Y-%m-%d %H:%M:%S")
    return f"[{wall}.250] [info] {message}\n" if bracket else f"{wall} [info] {message}\n"


def beat(seconds):
    return entry(seconds, "[process-memory] trigger=interval tree_rss_sum=812MB")


def old_page():
    """A rotated page: BOM, CRLF, a lone CR, DST and invalid stamps, a bad byte."""
    text = "".join([
        entry(0, "Starting app { version: '1.0.0' }"),
        entry(1, f"[account] Login-state transition (loggedOut: true → false, uuid: <none> → {A}), clearing oauth cache"),
        entry(2, f"[sessions-bridge] identity reevaluate: <none> → {ORG_A}:{A}"),
        entry(2, f"[LocalSessionManager] Initialization succeeded in 4ms: accountId={A}, orgId={ORG_A}"),
        entry(4, f"[CCD] Session {HOST} warmed successfully in 100ms"),
        entry(4, f"Mapping internal session {HOST} to CLI session {CLI}"),
        *(beat(second) for second in range(60, 601, 60)),
        entry(610, f"[CCD] CLI process job of session {HOST}: ended 0"),
        entry(620, f"[CCD start-wait] {HOST2} waited 12ms ended_by=init", bracket=True),
        entry(621, f"Mapping internal session {HOST2} to CLI session {CLI2}"),
        "2026-11-01 01:30:00 [info] repeated fall-back hour: Starting app\n",
        "2026-03-08 02:30:00 [info] skipped spring-forward hour: Starting app\n",
        "2026-13-45 10:00:00 [info] not a date: Starting app\n",
        "continuation without a stamp: Starting app\n",
        entry(630, f"[process-memory] split\rMapping internal session {HOST} to CLI session {CLI2}"),
    ]).replace("\n", "\r\n")
    bad = entry(640, "bad byte <>").encode("utf-8").replace(b"<>", b"\xff")
    return "\ufeff".encode("utf-8") + text.encode("utf-8") + bad


def hot_page():
    """The page being written: an account switch, teardown, quit, restart, a
    heartbeat gap and a line stamped after some of the tested ``now`` values."""
    return "".join([
        beat(700),
        entry(705, f"[account] Login-state transition (loggedOut: false → false, uuid: {A} → {B}), clearing oauth cache"),
        entry(706, f"[sessions-bridge] identity reevaluate: {ORG_A}:{A} → {ORG_B}:{B}"),
        entry(715, f"[CCD] Session {HOST} warmed successfully in 90ms"),
        entry(715, f"Mapping internal session {HOST} to CLI session {CLI}"),
        *(beat(second) for second in range(760, 1001, 60)),
        entry(1010, f"[CCD] Session {HOST} torn down"),
        entry(1020, "beforeQuit: closing windows"),
        entry(1030, "Starting app { version: '1.0.1' }"),
        beat(1031),
        beat(1400),
        entry(5000, f"Mapping internal session {HOST2} to CLI session {CLI2}"),
    ]).encode("utf-8")


def write_sidecars(desktop):
    for user, org, host, cli in ((A, ORG_A, HOST, CLI), (A, ORG_A, HOST2, CLI2), (B, ORG_B, HOST, CLI)):
        folder = desktop / "profile" / "claude-code-sessions" / user / org
        folder.mkdir(parents=True, exist_ok=True)
        (folder / f"{host}.json").write_text(json.dumps({"sessionId": host, "cliSessionId": cli}), encoding="utf-8")


ROWS = [
    ("a-run", CLI, worker.stamp(when(30)), "claude-desktop", ""),
    ("a-second-host", CLI2, worker.stamp(when(650)), "claude-desktop", ""),
    ("b-run", CLI, worker.stamp(when(800)), "claude-desktop", ""),
    ("after-teardown", CLI, worker.stamp(when(1015)), "claude-desktop", ""),
    ("unknown-session", "00000000-0000-4000-8000-0000000000ee", worker.stamp(when(30)), "claude-desktop", ""),
    ("not-desktop", CLI, worker.stamp(when(30)), "cli", ""),
]
ASSIGNED = [("a-run", worker.key(A)), ("a-second-host", worker.key(A)), ("b-run", worker.key(B))]


def _ledger(path, rows):
    with contextlib.closing(sqlite3.connect(path)) as conn, conn:
        conn.executescript("""
            create table cc_messages (message_key text primary key, session_id text not null,
                observed_at text not null, entrypoint text not null, source_path text not null);
            create table cc_desktop_message_accounts (message_key text primary key, account_key text not null);
        """)
        conn.executemany("insert into cc_messages values (?,?,?,?,?)", rows)


def _tables(path):
    with contextlib.closing(sqlite3.connect(path)) as conn:
        return (list(conn.execute("select * from cc_desktop_message_accounts order by message_key")),
                list(conn.execute("select * from cc_desktop_account_evidence order by message_key")))


def _strings(value):
    if isinstance(value, str):
        yield value
    elif isinstance(value, dict):
        for item in value.values():
            yield from _strings(item)
    elif isinstance(value, (tuple, list)):
        for item in value:
            yield from _strings(item)
    elif dataclasses.is_dataclass(value) and not isinstance(value, type):
        for field in dataclasses.fields(value):
            yield from _strings(getattr(value, field.name))


def settled():
    """Pages written by a test are seconds old; treat them as settled."""
    return patch.object(ev, "_settled", lambda version, before: True)


class LogReuseTests(unittest.TestCase):
    @contextlib.contextmanager
    def _world(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            logs, desktop = root / "logs", root / "desktop"
            logs.mkdir()
            (logs / "main1.log").write_bytes(old_page())
            (logs / "main.log").write_bytes(hot_page())
            (logs / "renderer.log").write_bytes(hot_page())
            write_sidecars(desktop)
            yield root, logs, desktop

    @contextlib.contextmanager
    def _counted(self):
        parsed = collections.Counter()
        real = ev._parse_page

        def counting(lines):
            parsed[Path(lines.name).name] += 1
            return real(lines)

        with patch.object(ev, "_parse_page", counting):
            yield parsed

    def _same(self, logs, desktop, cache, now, label=""):
        """The reused read equals the original reader at ``now``; returns the original."""
        original = _original_snapshot(logs, desktop, now)
        reused = ev.read_desktop_snapshot(logs, desktop, now, cache=cache)
        self.assertEqual(reused, original, label)
        for read in (ev.read_run_evidence, ev.read_observed_context_evidence):
            self.assertEqual(read(logs, desktop, EARLIEST, now, snapshot=reused),
                             read(logs, desktop, EARLIEST, now, snapshot=original), label)
        return original

    def test_reused_pages_match_the_original_reader_at_every_now(self):
        # Rising, then a clock set back, then rising again; some points lie
        # before the future-stamped line and one after it.
        nows = [when(3), when(650), when(1100), when(5000), when(6000), when(800), when(1500)]
        with self._world() as (_, logs, desktop), self._counted() as parsed, settled():
            cache = {}
            for now in nows:
                original = self._same(logs, desktop, cache, now, str(now))
                if now >= when(650):
                    self.assertEqual((original.auth[-1].ends_at, original.auth[-1].closed), (now, False))
            self.assertEqual(dict(parsed), {"main1.log": 1, "main.log": 1}, "each page parsed once")
            for now in nows:
                self.assertEqual(ev.read_desktop_snapshot(logs, desktop, now),
                                 _original_snapshot(logs, desktop, now), "without a cache")
            late = _original_snapshot(logs, desktop, when(6000))
            # The BOM-prefixed first line counts; repeated, nonexistent and
            # invalid stamps do not; the future line counts once reached.
            self.assertEqual(late.process[1], [when(0), when(1030)])
            self.assertEqual(late.process[2], [when(1020)])
            self.assertIn(when(5000), late.process[0])
            self.assertNotIn(when(5000), _original_snapshot(logs, desktop, when(1500)).process[0])
            self.assertTrue(ev.read_run_evidence(logs, desktop, EARLIEST, when(6000), snapshot=late))
            self.assertTrue(ev.read_observed_context_evidence(logs, desktop, EARLIEST, when(6000), snapshot=late))
            self.assertEqual(_original_snapshot(logs, desktop, when(3)).auth, [])

    def test_page_changes_rotation_and_restart_reparse_exactly_the_changed_pages(self):
        with self._world() as (_, logs, desktop), self._counted() as parsed, settled():
            old, hot = logs / "main1.log", logs / "main.log"
            with old.open("rb") as stream:
                if not ev.file_version(stream)[1]:
                    self.skipTest("this volume reports no reliable file version")
            state = {"cache": {}, "last": None}

            def step(name, reparsed, changed=True):
                parsed.clear()
                original = self._same(logs, desktop, state["cache"], when(6000), name)
                self._same(logs, desktop, state["cache"], when(1100), name)
                self.assertEqual(dict(parsed), reparsed, name)
                if state["last"] is not None:
                    self.assertEqual(original != state["last"], changed, name)
                self.assertEqual(set(state["cache"]), set(logs.glob("main*.log")), name)
                state["last"] = original

            def append(page, data):
                with page.open("ab") as stream:
                    stream.write(data)

            def same_size_and_mtime(page, rewrite):
                time.sleep(0.1)  # well past the file system's clock tick
                before = page.stat()
                with page.open("rb") as stream:
                    version = ev.file_version(stream)
                rewrite(page)
                os.utime(page, ns=(before.st_atime_ns, before.st_mtime_ns))
                after = page.stat()
                self.assertEqual((after.st_size, after.st_mtime_ns), (before.st_size, before.st_mtime_ns))
                with page.open("rb") as stream:
                    self.assertNotEqual(ev.file_version(stream), version)

            def nudge(page):
                data = page.read_bytes()
                self.assertEqual(data.count(b"10:12:40"), 1)
                with page.open("r+b") as stream:
                    stream.seek(data.index(b"10:12:40"))
                    stream.write(b"10:12:41")

            step("first read", {"main1.log": 1, "main.log": 1})
            step("nothing changed", {}, changed=False)
            append(hot, beat(1460).encode())
            step("appended line", {"main.log": 1})
            switch = entry(1500, f"[account] Login-state transition (loggedOut: false → false, "
                                 f"uuid: {B} → {A}), clearing oauth cache").encode()
            cut = switch.index(A.encode())
            append(hot, switch[:cut])
            step("half line", {"main.log": 1})
            append(hot, switch[cut:])
            step("line completed", {"main.log": 1})
            same_size_and_mtime(old, lambda page: page.write_bytes(
                page.read_bytes().replace(A.encode(), B.encode(), 1)))
            step("rewritten with the same size and mtime", {"main1.log": 1})
            same_size_and_mtime(hot, nudge)
            step("edited in place with the same size and mtime", {"main.log": 1})
            swap = logs / "swap.tmp"
            swap.write_bytes(old_page())
            before = old.stat()
            self.assertEqual(swap.stat().st_size, before.st_size)
            os.utime(swap, ns=(before.st_atime_ns, before.st_mtime_ns))
            os.replace(swap, old)
            step("replaced by another file of the same size and mtime", {"main1.log": 1})
            hot.rename(logs / "main2.log")
            hot.write_bytes((beat(1600) + entry(1610, f"[CCD] Session {HOST2} warmed successfully in 70ms")).encode())
            step("rotated", {"main.log": 1, "main2.log": 1})
            (logs / "main2.log").unlink()
            step("rotated page removed", {})
            hot.write_bytes(b"")
            step("truncated", {"main.log": 1})
            state["cache"] = {}
            step("worker restarted", {"main1.log": 1, "main.log": 1}, changed=False)

    def test_append_before_the_final_version_check_discards_only_the_changed_page(self):
        with self._world() as (_, logs, desktop), settled():
            page = logs / "main.log"
            now = when(6000)
            cache = {}
            original = ev._parse_page

            def append_before_check(stream):
                facts = original(stream)
                if Path(stream.name) == page:
                    with page.open("ab") as writer:
                        writer.write(beat(5001).encode())
                return facts

            with patch.object(ev, "_parse_page", append_before_check):
                initial = ev.read_desktop_snapshot(logs, desktop, now, cache=cache)
            self.assertNotIn(when(5001), initial.process[0])
            self.assertEqual(set(cache), {logs / "main1.log"})
            with self._counted() as parsed:
                replayed = self._same(logs, desktop, cache, now)
            self.assertIn(when(5001), replayed.process[0])
            self.assertEqual(dict(parsed), {"main.log": 1})

    def test_unreliable_unreadable_changing_or_recent_versions_read_like_the_original(self):
        flips = itertools.count(1)
        cases = [
            ("no file id", patch.object(ev, "file_version", lambda stream: (7, 0))),
            ("version unreadable", patch.object(ev, "file_version", side_effect=OSError("denied"))),
            ("changed during every read", patch.object(ev, "file_version", lambda stream: (7, 1, next(flips), 0, 0))),
            ("changed too recently", patch.object(ev, "SETTLE_NS", 10 ** 18)),
        ]
        with self._world() as (_, logs, desktop), self._counted() as parsed:
            for name, how in cases:
                with how:
                    cache = {}
                    for now in (when(1100), when(6000)):
                        parsed.clear()
                        self._same(logs, desktop, cache, now, name)
                        self.assertEqual(dict(parsed), {"main1.log": 1, "main.log": 1}, name)
                    self.assertEqual(cache, {}, name)

    def test_settled_needs_a_change_time_well_before_the_read(self):
        with tempfile.TemporaryDirectory() as directory:
            page = Path(directory) / "main.log"
            started = time.time_ns()
            page.write_bytes(beat(0).encode())
            with page.open("rb") as stream:
                version = ev.file_version(stream)
            if not version[1]:
                self.skipTest("this volume reports no reliable file version")
            self.assertFalse(ev._settled(version, started), "changed after the read began")
            self.assertFalse(ev._settled(version, time.time_ns() - 3 * 10 ** 9), "clock set back")
            self.assertTrue(ev._settled(version, time.time_ns() + 3 * 10 ** 9))

    def test_a_failed_read_keeps_the_last_verified_pages_and_recovers(self):
        with self._world() as (_, logs, desktop), self._counted() as parsed, settled():
            cache = {}
            self._same(logs, desktop, cache, when(6000))
            kept = dict(cache)
            with (logs / "main.log").open("ab") as page:
                page.write(beat(1460).encode())
            real_open = Path.open

            def locked(path, *args, **kwargs):
                if path.name == "main1.log":
                    raise PermissionError("held during a rotation")
                return real_open(path, *args, **kwargs)

            parsed.clear()
            with patch.object(Path, "open", locked):
                with self.assertRaises(PermissionError):
                    _original_snapshot(logs, desktop, when(6000))
                with self.assertRaises(PermissionError):
                    ev.read_desktop_snapshot(logs, desktop, when(6000), cache=cache)
            self.assertEqual(cache, kept)
            self.assertEqual(dict(parsed), {"main.log": 1})
            parsed.clear()
            self._same(logs, desktop, cache, when(6000))
            self.assertEqual(dict(parsed), {"main.log": 1})
            self.assertIsNot(cache[logs / "main.log"], kept[logs / "main.log"])
            self.assertIs(cache[logs / "main1.log"], kept[logs / "main1.log"])

    def test_memo_holds_parsed_facts_only_and_reports_its_resident_size(self):
        filler = ("[process-memory] trigger=interval tree_rss_sum=812MB browser=201MB renderer=388MB "
                  "gpu=96MB utility=127MB count=9 MARKER-TEXT")
        lines = [entry(second, f"Mapping internal session {HOST} to CLI session {CLI} MARKER-TEXT")
                 if second % 50 == 0 else entry(second, filler) for second in range(20_000)]
        with tempfile.TemporaryDirectory() as directory, settled():
            logs = Path(directory)
            page = logs / "main.log"
            page.write_text("".join(lines), encoding="utf-8")
            with page.open("rb") as stream:
                if not ev.file_version(stream)[1]:
                    self.skipTest("this volume reports no reliable file version")
            cache = {}
            ev._events(logs, when(10 ** 6), None, cache)  # warm up patterns and zone data
            cache.clear()
            gc.collect()
            tracemalloc.start()
            try:
                floor = tracemalloc.get_traced_memory()[0]
                ev._events(logs, when(10 ** 6), None, cache)
                gc.collect()
                resident = tracemalloc.get_traced_memory()[0] - floor
            finally:
                tracemalloc.stop()
            size = page.stat().st_size
            print(f"RESIDENT memo_bytes={resident} page_bytes={size} lines={len(lines)} "
                  f"bytes_per_line={resident / len(lines):.1f}")
            self.assertEqual(len(cache), 1)
            facts = cache[page][1]
            self.assertEqual((len(facts.instants), len(facts.events)), (20_000, 400))
            texts = list(_strings(cache))
            self.assertTrue(texts)
            self.assertTrue(all(text in KINDS or KEYLIKE.fullmatch(text) for text in texts), texts[:5])
            self.assertLess(resident, size)

    def test_pass_once_with_reused_pages_writes_exactly_what_a_fresh_read_writes(self):
        self.assertIs(worker._file_version, ev.file_version)
        with self._world() as (root, logs, desktop), self._counted() as parsed, settled(), \
                patch.object(worker, "now_utc", lambda: when(6000).astimezone(UTC)):
            cached, fresh = root / "cached.db", root / "fresh.db"
            for db in (cached, fresh):
                _ledger(db, ROWS)
            positions, log_cache = {}, {}

            def both():
                parsed.clear()
                result = worker.pass_once(cached, desktop, logs, root / "claude", positions, log_cache)
                reads = dict(parsed)
                self.assertEqual(result, worker.pass_once(fresh, desktop, logs, root / "claude"))
                self.assertEqual(_tables(cached), _tables(fresh))
                return result, reads

            self.assertEqual(both(), ((3, 2), {"main1.log": 1, "main.log": 1}))
            self.assertEqual(_tables(cached)[0], ASSIGNED)
            with (logs / "main.log").open("ab") as page:
                page.write("".join([
                    entry(1450, f"[CCD] Session {HOST} warmed successfully in 80ms"),
                    entry(1450, f"Mapping internal session {HOST} to CLI session {CLI}"),
                    beat(1460),
                    entry(1470, f"[CCD] CLI process job of session {HOST}: ended 0"),
                ]).encode())
            for db in (cached, fresh):
                with contextlib.closing(sqlite3.connect(db)) as conn, conn:
                    conn.execute("insert into cc_messages values (?,?,?,?,?)",
                                 ("b-late", CLI, worker.stamp(when(1465)), "claude-desktop", ""))
            self.assertEqual(both(), ((1, 2), {"main.log": 1}))
            self.assertEqual(_tables(cached)[0], sorted(ASSIGNED + [("b-late", worker.key(B))]))

    @unittest.skipUnless(os.name == "nt", "run_watch locks with msvcrt")
    def test_run_watch_keeps_unchanged_pages_between_its_passes(self):
        with self._world() as (root, logs, desktop), self._counted() as parsed, settled():
            db = root / "claude-code.db"
            _ledger(db, ROWS)
            endpoint = root / "endpoint.json"
            endpoint.write_text(json.dumps({"processId": 4242}), encoding="utf-8")
            alive = iter([True, True, False])
            first_pass = {}

            waits = []

            def wait_for_service(pid, seconds):
                self.assertEqual(pid, 4242)
                waits.append(seconds)
                if seconds and not first_pass:
                    first_pass.update(parsed)
                    with (logs / "main.log").open("ab") as page:
                        page.write(beat(1460).encode())
                return next(alive)

            with patch.object(worker, "process_alive", wait_for_service), contextlib.redirect_stdout(io.StringIO()):
                worker.run_watch(types.SimpleNamespace(server_pid=4242, endpoint=endpoint),
                                 db, desktop, logs, root / "claude")
            status = json.loads((root / "claude-attribution-status.json").read_text(encoding="utf-8"))
            self.assertEqual(waits, [0, worker.ACTIVE_SLEEP_SECONDS, worker.ACTIVE_SLEEP_SECONDS])
            self.assertEqual((status["state"], status["passes"]), ("watching", 2))
            self.assertEqual(first_pass, {"main1.log": 1, "main.log": 1})
            self.assertEqual(dict(parsed), {"main1.log": 1, "main.log": 2})
            self.assertEqual(_tables(db)[0], ASSIGNED)


if __name__ == "__main__":
    unittest.main()
