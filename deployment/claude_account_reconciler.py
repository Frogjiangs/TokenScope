"""TokenScope Claude Desktop account evidence ingestion (local only)."""

import argparse
import collections
import contextlib
import datetime as dt
import hashlib
import itertools
import json
import math
import os
from pathlib import Path
import sqlite3
import sys
import time
import uuid

from claude_desktop_run_evidence import (
    file_version as _file_version, _settled, read_auth_context, read_desktop_snapshot, read_observed_context_evidence,
    read_run_evidence, RunEvidence)


UTC = dt.timezone.utc
SECOND = dt.timedelta(seconds=1)
MILLISECOND = dt.timedelta(milliseconds=1)


def now_utc():
    return dt.datetime.now(UTC)


def stamp(when):
    return when.astimezone(UTC).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def guid(value):
    try:
        return str(uuid.UUID(str(value)))
    except (ValueError, AttributeError, TypeError):
        return None


def key(value):
    value = guid(value)
    return hashlib.sha256(value.encode("ascii")).hexdigest() if value else None


def read_json(path):
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def native_pointers(root, sessions):
    pointers = collections.defaultdict(set)
    for file in root.glob("*/claude-code-sessions/*/*/*.json"):
        data = read_json(file)
        cli = guid(data.get("lastAssistantCliSessionId"))
        response = guid(data.get("lastAssistantUuid"))
        owner, org = key(file.parent.parent.name), key(file.parent.name)
        host = data.get("sessionId")
        if cli in sessions and response and owner and org and isinstance(host, str):
            pointers[(cli, response)].add((owner, org, host))
    return pointers


def _pointer_lines(stream, targets, cached, positions, file):
    """Reuse offsets, never messages or ownership. Reopen and parse every hit.

    The offsets apply to this file version and exact target set only. A
    rotation, append, truncation or changed target requires the original
    bounded scan. A file modified during the scan is not memoized.
    """
    before = time.time_ns()
    version = _file_version(stream)
    identity = (version, frozenset(targets))
    def matches(line):
        return b'"assistant"' in line and any(candidate in line for candidate in targets)

    if cached and cached[0] == identity and version[1]:
        found = []
        for offset, size in cached[1]:
            stream.seek(offset)
            line = stream.readline()
            if len(line) != size or not matches(line):
                break
            found.append(line)
        else:
            if _file_version(stream) == version:
                positions[file] = cached
                yield from found
                return

    stream.seek(0, 2)
    start = max(0, stream.tell() - 16 * 1024 * 1024)
    stream.seek(start)
    if start:
        stream.readline()
    offsets = []
    offset = stream.tell()
    for line in stream:
        if matches(line):
            offsets.append((offset, len(line)))
            yield line
        offset += len(line)
    # A rewrite inside the same filesystem clock tick can preserve even
    # ChangeTime. Reuse offsets (including misses) only after a stable read.
    if version[1] and _file_version(stream) == version and _settled(version, before):
        positions[file] = (identity, offsets)


def recent_pointer_rows(db, claude_root, pointers, positions=None):
    """Find actual response UUIDs in the original, not account-copied, file."""
    by_session = collections.defaultdict(dict)
    # Keep at most one generation of source hints for this worker process.
    previous = positions or {}
    retained = {}
    projects = (claude_root / "projects").resolve()
    for (session, response), owners in pointers.items():
        if len(owners) == 1:
            by_session[session][response] = next(iter(owners))
    for cli, candidates in by_session.items():
        files = db.execute("""
            select source_path from cc_messages where session_id=? and entrypoint='claude-desktop'
            group by source_path order by max(observed_at) desc
        """, (cli,)).fetchall()
        targets = {r.encode("ascii") for r in candidates}
        for (file,) in files:
            path = Path(file).resolve()
            if not path.is_relative_to(projects) or path.suffix.lower() != ".jsonl":
                continue
            try:
                with path.open("rb") as stream:
                    for line in _pointer_lines(stream, targets, previous.get(path), retained, path):
                        try:
                            raw = json.loads(line)
                        except ValueError:
                            continue
                        if not isinstance(raw, dict):
                            continue
                        response = guid(raw.get("uuid"))
                        message = raw.get("message")
                        if (response not in candidates or not isinstance(message, dict)
                                or raw.get("type") != "assistant" or guid(raw.get("sessionId")) != cli
                                or raw.get("entrypoint") != "claude-desktop"):
                            continue
                        mid = message.get("id")
                        at = raw.get("timestamp")
                        if not isinstance(mid, str) or not isinstance(at, str):
                            continue
                        match = db.execute("""
                            select 1 from cc_messages where message_key=? and session_id=? and observed_at=?
                            and entrypoint='claude-desktop'
                        """, (mid, cli, at)).fetchone()
                        if match:
                            owner, org, host = candidates[response]
                            yield cli, mid, owner, org, host, dt.datetime.fromisoformat(at).astimezone(UTC)
            except OSError:
                continue
    if positions is not None:
        positions.clear()
        positions.update(retained)


def process_creation(claude_root, cli, host):
    """Optional live evidence. Closed runs remain available without psutil."""
    try:
        import psutil
    except ImportError:
        return None
    matches = set()
    for file in (claude_root / "sessions").glob("*.json"):
        session = read_json(file)
        if (guid(session.get("sessionId")) != cli or session.get("hostSessionId") != host
                or session.get("entrypoint") != "claude-desktop"):
            continue
        try:
            proc = psutil.Process(int(session["pid"]))
            parent = proc.parent()
            args = proc.cmdline()
            born = proc.create_time()
            recorded = (int(session["procStart"]) - 116444736000000000) / 10_000_000
            bound = any(
                guid((arg.split("=", 1)[1] if "=" in arg else args[i + 1]).strip("\"' ")) == cli
                for i, arg in enumerate(args[:-1]) if arg.split("=", 1)[0] in ("--resume", "--session-id")
            )
            if (proc.is_running() and proc.name().lower() == "claude.exe" and parent
                    and parent.name().lower() == "claude.exe" and abs(born - recorded) < 0.1 and bound):
                # Exclude the process-creation second from a multi-record claim.
                matches.add(dt.datetime.fromtimestamp(math.floor(born) + 1, UTC))
        except (KeyError, ValueError, OSError, TypeError, psutil.Error):
            continue
    return next(iter(matches)) if len(matches) == 1 else None


SCHEMA = """
create table if not exists cc_desktop_account_evidence (
  message_key text primary key, account_key text not null, source text not null,
  starts_at text not null, ends_at text not null
);
create trigger if not exists cc_desktop_account_requires_evidence
before insert on cc_desktop_message_accounts
when not exists (select 1 from cc_desktop_account_evidence
   where message_key=new.message_key and account_key=new.account_key)
begin select raise(ignore); end;
"""


# Start with indexed proof keys and eliminate linked rows before looking up
# the original message. This also repairs a missing link on a quiet pass.
ASSIGN_EVIDENCE = """
    insert or ignore into cc_desktop_message_accounts(message_key,account_key)
    select e.message_key,e.account_key from cc_desktop_account_evidence e
    cross join cc_messages m on m.message_key=e.message_key
    where not exists (select 1 from cc_desktop_message_accounts a where a.message_key=e.message_key)
      and m.entrypoint='claude-desktop' and m.observed_at>=e.starts_at and m.observed_at<e.ends_at
"""


def pending_receipts(pending, exact, runs, observed):
    """Build receipts for pending rows; rows without any candidate create no map keys."""
    if not (exact or runs or observed):
        return []
    receipts = []
    for mid, cli, text in pending:
        if not (exact.get(mid) or runs.get(cli) or observed.get(cli)):
            continue
        at = dt.datetime.fromisoformat(text).astimezone(UTC)
        strong = list(exact.get(mid, ())) + [r for r in runs.get(cli, ()) if r.starts_at <= at < r.ends_at]
        weak = [r for r in observed.get(cli, ()) if r.starts_at <= at < r.ends_at]
        # Observed open runs only ever confirm or fill in: any disagreement
        # with a response anchor or closed run leaves the response unassigned.
        if len({r.account_key for r in strong + weak}) != 1:
            continue
        proof = min(strong or weak, key=lambda r: r.ends_at - r.starts_at)
        receipts.append((mid, proof.account_key, proof.source, stamp(proof.starts_at), stamp(proof.ends_at)))
    return receipts


PENDING_DESKTOP = """
    select m.message_key,m.session_id,m.observed_at
    from cc_messages m not indexed left join cc_desktop_message_accounts a using(message_key)
    where a.message_key is null and m.entrypoint='claude-desktop'
"""


# Quota readings and other clients' messages change this database all day long
# without touching the rows above. One stored value tells them apart: a trigger
# replaces it when a column of that query changes in place, when a row is
# deleted, or when a row is stored under an explicit number. While the value
# stays, both tables were only appended to, because SQLite numbers every other
# new row after the last one. Appends, completed usage and repricing match no
# trigger, so ordinary ingestion writes nothing extra.
#
# Without an explicit number a BEFORE INSERT trigger sees -1; the AFTER INSERT
# one catches a real -1. REPLACE drops the old row without a DELETE trigger,
# but its key is then among the appended rows, where _carry looks for it.
APPEND_EPOCH = "desktop.append_epoch"
APPEND_COLUMNS = {
    "cc_messages": ("rowid", "message_key", "session_id", "observed_at", "entrypoint"),
    "cc_desktop_message_accounts": ("rowid", "message_key"),
}


def _append_guards():
    guards = {}
    for table, columns in APPEND_COLUMNS.items():
        old, new = (",".join(f"{row}.{column}" for column in columns) for row in ("OLD", "NEW"))
        for event, when in (("BEFORE INSERT", "NEW.rowid<>-1"), ("AFTER INSERT", "NEW.rowid<1"),
                            ("AFTER UPDATE", f"({old}) IS NOT ({new})"), ("AFTER DELETE", "1")):
            name = f"cc_append_{table}_{event.replace(' ', '_')}"
            guards[name] = (f"CREATE TRIGGER {name} {event} ON {table} WHEN {when} "
                            f"BEGIN UPDATE cc_meta SET value=hex(randomblob(16)) WHERE key='{APPEND_EPOCH}'; END")
    return guards


APPEND_GUARDS = _append_guards()


def append_proof(db):
    """(schema, epoch, last message, last link) now, or None unless every guard is exactly ours."""
    names = ",".join("?" * len(APPEND_GUARDS))
    found = dict(db.execute(
        f"select name,sql from sqlite_schema where name='cc_meta' or name in ({names})", tuple(APPEND_GUARDS)))
    if not found.pop("cc_meta", None) or found != APPEND_GUARDS:
        return None
    # The schema version also moves when a guard was dropped and restored in
    # between, and after VACUUM, which may renumber the rows.
    schema = db.execute("pragma main.schema_version").fetchone()[0]
    epoch, messages, links = db.execute("""
        select (select value from cc_meta where key=?),
               (select coalesce(max(rowid),0) from cc_messages),
               (select coalesce(max(rowid),0) from cc_desktop_message_accounts)
    """, (APPEND_EPOCH,)).fetchone()
    return (schema, epoch, messages, links) if epoch else None


def guard_appends(db):
    """Install the guards once. Without them attribution still works and scans every time."""
    if append_proof(db) is not None:
        return
    with contextlib.suppress(sqlite3.OperationalError), db:
        db.execute("begin immediate")
        db.execute("insert or replace into cc_meta(key,value) values (?,hex(randomblob(16)))", (APPEND_EPOCH,))
        for name, definition in APPEND_GUARDS.items():
            db.execute(f"drop trigger if exists {name}")
            db.execute(definition)
        # The service stores its usage through these triggers. Compile each kind
        # of write first: guards that do not fit this database are never committed.
        for table in APPEND_COLUMNS:
            for write in (f"insert into {table}(message_key) values('')",
                          f"update {table} set message_key=''", f"delete from {table}"):
                db.execute("explain " + write)


class PendingDesktopRows:
    """Rows of the last scan, followed through appends while the guards vouch for the rest."""

    MAX_BYTES = 24 * 1024 * 1024
    # A bulk import is cheaper to handle with the ordinary streaming query.
    # Never materialize an unbounded set of new keys from unrelated clients.
    MAX_APPEND_ROWS = 4096

    def __init__(self):
        self.hits = self.scans = self.drift = 0
        self._scanned = 0.0
        self._db = self._identity = self._version = self._proof = self._rows = None

    def close(self):
        db = self._db
        self._db = self._identity = self._version = self._proof = self._rows = None
        if db is not None:
            db.close()

    @staticmethod
    def identity(path):
        info = path.stat()
        return path, info.st_dev, info.st_ino

    @classmethod
    def _fits(cls, rows):
        if len(rows) > 100_000:
            return False
        # The fixed SELECT yields three-element tuples. Include the values
        # themselves, including wide text or binary values in old databases.
        size = sys.getsizeof(rows) + len(rows) * sys.getsizeof((None, None, None))
        return size + sum(map(sys.getsizeof, itertools.chain.from_iterable(rows))) <= cls.MAX_BYTES

    def has_guards(self, identity):
        # Only skip installation. read() checks the actual guards again inside
        # the same read snapshot as the appended rows after every commit.
        return identity == self._identity and self._proof is not None

    def _carry(self, db, proof):
        """Bring the rows up to this snapshot from appended rows alone; None asks for a scan."""
        known = self._proof
        if self._rows is None or self.drift or not proof or not known or proof[:2] != known[:2]:
            return None
        messages, links = known[2:]
        # A lower end means an older copy was put in place. After the largest
        # possible row number SQLite assigns random ones.
        # The limit can be reached and a random key assigned between reads.
        if (max(proof[2:]) == (1 << 63) - 1 or proof[2] < messages or proof[3] < links
                or proof[2] - messages + proof[3] - links > self.MAX_APPEND_ROWS):
            return None
        rows = self._rows
        added = {mid for mid, in db.execute(
            "select message_key from cc_messages not indexed where rowid>?", (messages,))}
        if added and any(row[0] in added for row in rows):
            return None
        linked = {mid for mid, in db.execute(
            "select message_key from cc_desktop_message_accounts not indexed where rowid>?", (links,))}
        if linked:
            rows = [row for row in rows if row[0] not in linked]
        tail = list(db.execute(PENDING_DESKTOP + " and m.rowid>?", (messages,))) if added else []
        return rows + tail if tail else rows

    def read(self, path, expected=None):
        try:
            identity = self.identity(path)
            if expected is not None and expected != identity:
                raise OSError("Account database changed while opening")
            reliable = identity[1] and identity[2]
            if not reliable or self._identity != identity:
                self.close()
                self._db = sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=8)
                self._identity = identity
            db = self._db
            # data_version is specific to a connection. Pin a single read
            # snapshot and release it before opening any evidence files.
            with db:
                db.execute("begin")
                db.execute("select 1 from sqlite_schema limit 1").fetchone()
                version = db.execute("pragma main.data_version").fetchone()[0]
                if self.identity(path) != identity:
                    raise OSError("Account database replaced during read")
                due = time.monotonic() - self._scanned >= FORCED_PASS_SECONDS
                if not due and self._rows is not None and version == self._version:
                    self.hits += 1
                    return self._rows
                proof = append_proof(db)
                rows = self._carry(db, proof)
                if rows is not None and not due:
                    self.hits += 1
                else:
                    # Every half hour the table itself is read again. Any
                    # difference means a writer got past the guards: from then
                    # on this process scans after every commit.
                    if rows is not None:
                        self.scans += 1
                        if any(a != b for a, b in itertools.zip_longest(rows, db.execute(PENDING_DESKTOP))):
                            self.drift += 1
                            rows = None
                    if rows is None:
                        self._rows = None
                        self.scans += 1
                        rows = list(db.execute(PENDING_DESKTOP))
                    self._scanned = time.monotonic()
            if reliable and (rows is self._rows or self._fits(rows)):
                self._rows, self._version, self._proof = rows, version, proof
            else:
                self.close()
            return rows
        except (sqlite3.Error, OSError):
            self.close()
            raise


def pass_once(db_path, desktop_root, log_root, claude_root, positions=None, log_cache=None, pending_cache=None):
    identity = pending_cache.identity(db_path) if pending_cache is not None else None
    with contextlib.closing(sqlite3.connect(db_path.as_uri() + "?mode=rw", uri=True, timeout=8)) as db:
        db.executescript(SCHEMA)
        if pending_cache is None:
            pending = list(db.execute(PENDING_DESKTOP))
        else:
            if not pending_cache.has_guards(identity):
                guard_appends(db)
            pending = pending_cache.read(db_path, identity)
        if not pending:
            if positions is not None:
                positions.clear()
            return 0, 0
        until = now_utc()
        # Reading by timestamp forced random table lookups for the entire
        # ledger. Only the earliest observation matters to the proof window.
        earliest = dt.datetime.fromisoformat(min(row[2] for row in pending)).astimezone(UTC)
        snapshot = read_desktop_snapshot(log_root, desktop_root, until, cache=log_cache)
        runs = collections.defaultdict(list)
        for run in read_run_evidence(log_root, desktop_root, earliest, until, snapshot=snapshot):
            runs[run.session_id].append(run)
        sessions = {s for _, s, _ in pending}
        pointers = native_pointers(desktop_root, sessions)
        exact = collections.defaultdict(list)
        if pointers:
            # A still-running CLI may have started before the earliest
            # pending response; the auth scope must cover its actual birth.
            contexts = read_auth_context(log_root, dt.datetime.min.replace(tzinfo=UTC), until, snapshot=snapshot)
            for cli, mid, owner, org, host, at in recent_pointer_rows(db, claude_root, pointers, positions):
                candidates = [a for a in contexts if a.starts_at <= at < a.ends_at]
                if len(candidates) != 1:
                    continue
                auth = candidates[0]
                if auth.account_key != owner or auth.organization_key != org:
                    continue
                exact[mid].append(RunEvidence(cli, owner, at, at + MILLISECOND, "desktop-response-anchor"))
                born = process_creation(claude_root, cli, host)
                if born and auth.starts_at <= born <= at:
                    runs[cli].append(RunEvidence(cli, owner, born, at + MILLISECOND, "desktop-live-response-bound"))
        elif positions is not None:
            positions.clear()
        observed = collections.defaultdict(list)
        for run in read_observed_context_evidence(log_root, desktop_root, earliest, until, sessions, snapshot=snapshot):
            observed[run.session_id].append(run)
        receipts = pending_receipts(pending, exact, runs, observed)
        with db:
            db.executemany("insert or ignore into cc_desktop_account_evidence values (?,?,?,?,?)", receipts)
            changed = db.execute(ASSIGN_EVIDENCE).rowcount
        return changed, len(pending) - changed


FORCED_PASS_SECONDS = 30 * 60
ACTIVE_SLEEP_SECONDS = 8
MAX_IDLE_SLEEP_SECONDS = 60


def _stat_entries(paths):
    entries = []
    for path in paths:
        try:
            info = path.stat()
        except OSError:
            continue
        entries.append((str(path).lower(), info.st_size, info.st_mtime_ns))
    return entries


def input_signature(db_path, desktop_root, log_root, claude_root):
    """Cheap fingerprint of the file inputs pass_once reads (stat only, no content).

    A pass re-reads the Desktop main*.log files (hundreds of MB) and the
    session sidecars; when none of them or the CLI session files changed since
    the previous pass, the file inputs cannot assign anything new, so it is
    skipped. The database side is tracked separately by desktop_rows_since.
    """
    paths = sorted(Path(log_root).glob("main*.log"))
    paths += sorted(Path(desktop_root).glob("*/claude-code-sessions/*/*/*.json"))
    paths += sorted((Path(claude_root) / "sessions").glob("*.json"))
    digest = hashlib.sha256()
    for entry in sorted(_stat_entries(paths)):
        digest.update(repr(entry).encode("utf-8"))
    return digest.hexdigest()


def desktop_rows_since(db_path, last_rowid):
    """Return (changed, max_rowid) for new claude-desktop rows after last_rowid."""
    try:
        with contextlib.closing(sqlite3.connect(
                db_path.as_uri() + "?mode=ro", uri=True, timeout=8)) as db:
            max_rowid = db.execute("select coalesce(max(rowid),0) from cc_messages").fetchone()[0]
            if max_rowid < last_rowid:
                return True, max_rowid
            if max_rowid == last_rowid:
                return False, max_rowid
            desktop = db.execute(
                "select count(*) from cc_messages where rowid > ? and entrypoint='claude-desktop'",
                (last_rowid,)).fetchone()[0]
            return desktop > 0, max_rowid
    except (sqlite3.Error, OSError):
        return True, last_rowid


def run_watch(args, db_path, desktop, logs, claude):
    import msvcrt

    pid = args.server_pid
    lock_path = db_path.parent / ".claude-attribution.lock"
    with lock_path.open("a+b") as lock, contextlib.closing(PendingDesktopRows()) as pending_cache:
        status = db_path.parent / "claude-attribution-status.json"
        for attempt in range(12):
            lock.seek(0)
            try:
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
                break
            except OSError:
                if attempt == 11 or read_json(status).get("serverPid") == pid:
                    return
                time.sleep(1)
        previous = None
        last_signature = None
        last_rowid = 0
        last_pass = 0.0
        last_result = {}
        sleep_seconds = ACTIVE_SLEEP_SECONDS
        passes = skipped = 0
        positions = {}
        # Parsed facts of unchanged main*.log pages, in this process only. An
        # entry is valid only for its page's version, which every pass checks
        # again, so a failed pass or one with nothing pending needs no reset.
        log_cache = {}
        delay = 0
        while process_alive(pid, delay) and read_json(args.endpoint).get("processId") == pid:
            # Change-triggered: a pass runs only when a file input changed, a new
            # Desktop message arrived, or at least every 30 minutes (live-process
            # evidence has no file event).
            try:
                signature = input_signature(db_path, desktop, logs, claude)
            except OSError:
                signature = None
            desktop_changed, max_rowid = desktop_rows_since(db_path, last_rowid)
            due = (signature is None or signature != last_signature or desktop_changed
                   or time.monotonic() - last_pass >= FORCED_PASS_SECONDS)
            if due:
                started = time.perf_counter()
                try:
                    added, unresolved = pass_once(db_path, desktop, logs, claude, positions, log_cache, pending_cache)
                    last_result = {"pendingDesktopRecords": unresolved, "lastAssigned": added}
                    state = {"state": "watching", **last_result, "at": stamp(now_utc())}
                    last_signature = signature
                    last_rowid = max_rowid
                except (OSError, ValueError, sqlite3.Error) as error:
                    pending_cache.close()
                    state = {"state": "retrying", "errorType": type(error).__name__, "at": stamp(now_utc())}
                passes += 1
                last_pass = time.monotonic()
                state["lastPassAt"] = stamp(now_utc())
                state["lastPassMs"] = round((time.perf_counter() - started) * 1000)
                sleep_seconds = ACTIVE_SLEEP_SECONDS
            else:
                skipped += 1
                state = {"state": "idle_unchanged", **last_result, "at": stamp(now_utc()),
                         "lastAssigned": 0}
                # Desktop logs a heartbeat every 60 s, so the first full-length
                # wait normally ends in a pass. Release the rows after a second.
                if sleep_seconds == MAX_IDLE_SLEEP_SECONDS:
                    pending_cache.close()
                sleep_seconds = min(MAX_IDLE_SLEEP_SECONDS, sleep_seconds * 2)
            state.update(serverPid=pid, workerPid=os.getpid(), passes=passes, skippedUnchanged=skipped,
                         pendingReused=pending_cache.hits, pendingScans=pending_cache.scans,
                         nextCheckSeconds=sleep_seconds, trigger="desktop_rows_files_or_30_min")
            if pending_cache.drift:
                state["pendingDrift"] = pending_cache.drift
            temp = status.with_suffix(".tmp")
            try:
                temp.write_text(json.dumps(state), encoding="utf-8")
                temp.replace(status)
            except OSError:
                pass
            outcome = (state["state"], state.get("pendingDesktopRecords"))
            if outcome != previous or state.get("lastAssigned"):
                print(json.dumps(state), flush=True)
                previous = outcome
            delay = sleep_seconds


def process_alive(pid, wait_seconds=0):
    """Wait on the service itself so shutdown releases SQLite and the lock immediately."""
    import ctypes
    from ctypes import wintypes

    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    api.OpenProcess.restype = wintypes.HANDLE
    api.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    api.WaitForSingleObject.restype = wintypes.DWORD
    api.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = api.OpenProcess(0x00100000, False, pid)
    if not handle:
        return False
    try:
        return api.WaitForSingleObject(handle, int(1000 * wait_seconds)) == 0x102
    finally:
        api.CloseHandle(handle)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("db", type=Path)
    parser.add_argument("--desktop-root", type=Path)
    parser.add_argument("--log-root", type=Path)
    parser.add_argument("--claude-root", type=Path)
    parser.add_argument("--server-pid", type=int)
    parser.add_argument("--endpoint", type=Path)
    args = parser.parse_args()
    app = Path(os.environ["LOCALAPPDATA"])
    inputs = (args.db.resolve(), args.desktop_root or app / "Claude-Data",
              args.log_root or app / "Claude" / "logs", args.claude_root or Path.home() / ".claude")
    if args.server_pid and args.endpoint:
        run_watch(args, *inputs)
    else:
        assigned, pending = pass_once(*inputs)
        print(json.dumps({"assigned": assigned, "pendingDesktopRecords": pending}))
