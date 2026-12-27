"""Finite Claude Desktop run evidence, never a session-wide ownership guess.

Native main*.log timestamps use the host's documented America/New_York zone.
The logs have second precision, so identity/mapping/start boundary seconds are
excluded. All returned intervals are half-open UTC intervals. No credentials,
transcript bodies, or process memory are read here. A caller may keep what was
parsed from an unchanged log page for its own process; the ``now`` cut, auth
contexts and every interval are still recomputed for each request.
"""

from __future__ import annotations

import bisect
import datetime as dt
import hashlib
import json
import os
import pathlib
import re
import time
import uuid
from collections import defaultdict
from dataclasses import dataclass
from zoneinfo import ZoneInfo

UTC = dt.timezone.utc
HOST_ZONE = ZoneInfo("America/New_York")
SECOND = dt.timedelta(seconds=1)
UUID = r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}"
HOST = r"local_" + UUID
STAMP = re.compile(r"^\[?(\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2})")
LOGIN = re.compile(
    r"\[account\] Login-state transition \(loggedOut: (true|false).*?(true|false), uuid: "
)
IDENTITY = re.compile(
    r"\[LocalSessionManager\] Initialization succeeded.*?accountId=("
    + UUID + r"), orgId=(" + UUID + r")"
)
BRIDGE = "[sessions-bridge] identity reevaluate:"
PAIR = re.compile(r"(" + UUID + r"):(" + UUID + r")")
READY = re.compile(r"\[CCD start-wait\] (" + HOST + r").*?\bended_by=init\b")
WARM = re.compile(r"\[CCD\] Session (" + HOST + r") warmed successfully\b")
END = re.compile(
    r"\[CCD\] (?:CLI process job of session (" + HOST
    + r"): ended\b|Session (" + HOST + r") torn down\b)"
)
MAPPING = re.compile(
    r"Mapping internal session (" + HOST + r") to CLI session (" + UUID + r")\b"
)
APP_START = re.compile(r"\bStarting app\b")
APP_QUIT = re.compile(r"\bbeforeQuit:|\bwillQuit:|quitting the app")
# While the app runs it logs a [process-memory] heartbeat every 60 s (measured
# 2026-12-11 over 38,820 heartbeats: p50 60 s, p99 65 s). A longer silence
# means the process was not logging (asleep, stopped, or a rotated page is
# missing), so an observed run never spans it.
HEARTBEAT_GAP = dt.timedelta(minutes=5)
OBSERVED_SOURCE = "desktop-auth-context-observed-v1"
# A parsed page is kept only when its change time lies this far before the
# read began: any later write, even within the file system's clock tick,
# then gives the page a different version.
SETTLE_NS = 2_000_000_000
_FILETIME_UNIX_EPOCH = 116_444_736_000_000_000  # 100 ns ticks, 1601 to 1970

if os.name == "nt":
    import ctypes
    import msvcrt
    from ctypes import wintypes

    class _FileBasicInfo(ctypes.Structure):
        _fields_ = [("creation", ctypes.c_int64), ("access", ctypes.c_int64),
                    ("write", ctypes.c_int64), ("change", ctypes.c_int64), ("attributes", wintypes.DWORD)]

    _basic_info = ctypes.WinDLL("kernel32", use_last_error=True).GetFileInformationByHandleEx
    _basic_info.argtypes = (wintypes.HANDLE, ctypes.c_int, ctypes.POINTER(_FileBasicInfo), wintypes.DWORD)
    _basic_info.restype = wintypes.BOOL


def file_version(stream):
    """(volume, file id, change time, write time, size) of an open file.

    The file id is 0 when the version is not reliable: nothing derived from
    the file may then be reused.
    """
    info = os.fstat(stream.fileno())
    if not info.st_dev or not info.st_ino:
        return (info.st_dev, 0)
    if os.name == "nt":
        # Some Windows runtimes expose creation time in st_ctime. LastWrite
        # can be restored by an in-place editor, so read ChangeTime instead.
        times = _FileBasicInfo()
        handle = msvcrt.get_osfhandle(stream.fileno())
        if not _basic_info(handle, 0, ctypes.byref(times), ctypes.sizeof(times)) or not times.change:
            return (info.st_dev, 0)
        return (info.st_dev, info.st_ino, times.change, times.write, info.st_size)
    return (info.st_dev, info.st_ino, info.st_ctime_ns, info.st_mtime_ns, info.st_size)


def _settled(version, before_ns: int) -> bool:
    """Whether the version's change time is SETTLE_NS before ``before_ns``.

    A clock set back past the change leaves the page unsettled, so not kept.
    """
    change = version[2]
    if os.name == "nt":
        change = (change - _FILETIME_UNIX_EPOCH) * 100
    return change <= before_ns - SETTLE_NS


@dataclass(frozen=True)
class RunEvidence:
    session_id: str
    account_key: str
    starts_at: dt.datetime
    ends_at: dt.datetime
    source: str


@dataclass(frozen=True)
class AuthContext:
    account_key: str
    organization_key: str
    starts_at: dt.datetime
    ends_at: dt.datetime
    source: str
    closed: bool


@dataclass(frozen=True)
class _Event:
    at: dt.datetime
    kind: str
    value: tuple[str, ...]


def _canonical(value: object) -> str | None:
    if not isinstance(value, str):
        return None
    try:
        return str(uuid.UUID(value)).lower()
    except ValueError:
        return None


def _key(value: str) -> str:
    return hashlib.sha256(value.encode("ascii")).hexdigest()


def _host(value: object) -> str | None:
    if not isinstance(value, str):
        return None
    parsed = _canonical(value.removeprefix("local_"))
    return "local_" + parsed if parsed else None


def _utc(value: dt.datetime) -> dt.datetime:
    if value.tzinfo is None or value.utcoffset() is None:
        raise ValueError("Evidence bounds must be timezone-aware.")
    return value.astimezone(UTC)


def _order(event: _Event):
    return (event.at, event.kind, event.value)


@dataclass(frozen=True)
class _PageFacts:
    """What the reader derives from one log page version, before the
    per-request ``now`` cut: instants and hashed or canonical ids, no text."""
    events: tuple[_Event, ...]
    instants: tuple[dt.datetime, ...]
    starts: tuple[dt.datetime, ...]
    quits: tuple[dt.datetime, ...]

    def until(self, now: dt.datetime):
        """The facts of lines stamped at or before ``now``; later lines are skipped."""
        return (self.events[:bisect.bisect_right(self.events, now, key=lambda event: event.at)],
                self.instants[:bisect.bisect_right(self.instants, now)],
                self.starts[:bisect.bisect_right(self.starts, now)],
                self.quits[:bisect.bisect_right(self.quits, now)])


def _parse_page(lines) -> _PageFacts:
    events: set[_Event] = set()
    instants: set[dt.datetime] = set()
    starts: set[dt.datetime] = set()
    quits: set[dt.datetime] = set()
    for line in lines:
        stamp = STAMP.match(line)
        if not stamp:
            continue
        try:
            wall = dt.datetime.fromisoformat(stamp[1])
            low = wall.replace(tzinfo=HOST_ZONE, fold=0)
            high = wall.replace(tzinfo=HOST_ZONE, fold=1)
            if low.utcoffset() != high.utcoffset():
                # Neither a repeated nor a nonexistent DST hour has an
                # unambiguous UTC instant in this native log format.
                continue
            at = low.astimezone(UTC)
        except ValueError:
            continue
        instants.add(at)
        if APP_START.search(line):
            starts.add(at)
        if APP_QUIT.search(line):
            quits.add(at)
        if match := LOGIN.search(line):
            ids = re.findall(UUID, line[match.end():].split("),", 1)[0])
            account = _canonical(ids[-1]) if ids and match[2] == "false" else None
            events.add(_Event(at, "login", (_key(account),) if account else ()))
        if match := IDENTITY.search(line):
            events.add(_Event(at, "principal", (_key(match[1].lower()), _key(match[2].lower()))))
        if BRIDGE in line:
            state = line.split(BRIDGE, 1)[1].strip()
            pairs = PAIR.findall(state)
            value = ((_key(pairs[-1][1].lower()), _key(pairs[-1][0].lower()))
                     if pairs and not state.endswith("<none>") else ())
            events.add(_Event(at, "bridge", value))
        if match := READY.search(line) or WARM.search(line):
            events.add(_Event(at, "ready", (match[1].lower(),)))
        if match := END.search(line):
            events.add(_Event(at, "end", ((match[1] or match[2]).lower(),)))
        if match := MAPPING.search(line):
            events.add(_Event(at, "map", (match[1].lower(), match[2].lower())))
    return _PageFacts(tuple(sorted(events, key=_order)), tuple(sorted(instants)),
                      tuple(sorted(starts)), tuple(sorted(quits)))


def _page_facts(file: pathlib.Path, lines, cache: dict | None, retained: dict) -> _PageFacts:
    """Facts of the open page, reused from ``cache`` only for the same version.

    The version comes from this handle. A page is kept for later passes only
    when its version is reliable, identical before and after the full read,
    and settled; otherwise it is read like the original every time.
    """
    if cache is None:
        return _parse_page(lines)
    before = time.time_ns()
    try:
        version = file_version(lines)
    except OSError:
        version = (0, 0)
    known = cache.get(file)
    if version[1] and known is not None and known[0] == version:
        retained[file] = known
        return known[1]
    facts = _parse_page(lines)
    try:
        unchanged = file_version(lines) == version
    except OSError:
        unchanged = False
    if version[1] and unchanged and _settled(version, before):
        retained[file] = (version, facts)
    return facts


def _events(log_root: pathlib.Path, now: dt.datetime, process=None, cache: dict | None = None) -> list[_Event]:
    result: set[_Event] = set()
    retained: dict = {}
    for file in sorted(log_root.glob("main*.log")):
        # A read/rotation failure must not silently omit an identity transition.
        with file.open(encoding="utf-8-sig", errors="replace") as lines:
            facts = _page_facts(file, lines, cache, retained)
        events, *timeline = facts.until(now)
        result.update(events)
        if process is not None:
            for into, items in zip(process, timeline):
                into.extend(items)
    if cache is not None:
        # One generation: a page that vanished, changed or could not be
        # verified in this read is dropped. A failed read keeps the last one.
        cache.clear()
        cache.update(retained)
    return sorted(result, key=_order)


def _auth(events: list[_Event], now: dt.datetime) -> list[AuthContext]:
    grouped: dict[dt.datetime, list[_Event]] = defaultdict(list)
    for event in events:
        if event.kind in ("login", "principal", "bridge"):
            grouped[event.at].append(event)
    account: str | None = None
    identity: tuple[str, str] | None = None
    begin: dt.datetime | None = None
    result: list[AuthContext] = []

    def close(at: dt.datetime) -> None:
        nonlocal begin
        if begin is not None and identity is not None and begin < at:
            result.append(AuthContext(*identity, begin, at, "desktop-auth-chain-v1", True))
        begin = None

    for at, batch in sorted(grouped.items()):
        logins = {event.value for event in batch if event.kind == "login"}
        if logins:
            target = next(iter(logins))[0] if len(logins) == 1 and next(iter(logins)) else None
            if target != account or len(logins) != 1:
                close(at)
                account = target
                identity = None
        # LocalSessionManager may finish loading an old account's namespace
        # during sign-in. Only the effective login's principals corroborate
        # its bridge; an old account's cached manager is not an auth switch.
        principals = {event.value for event in batch if event.kind == "principal"
                      and event.value[0] == account}
        bridges = {event.value for event in batch if event.kind == "bridge"}
        if bridges or principals:
            positive = {pair for pair in bridges if len(pair) == 2 and pair[0] == account}
            if bridges:
                candidate = next(iter(positive)) if len(positive) == 1 else ()
                confirmed_login = logins == {(account,)} if account else False
                cleared_then_bound = () not in bridges or confirmed_login or principals == {candidate}
                valid = (candidate if candidate and cleared_then_bound
                         and (not principals or principals == {candidate}) else None)
            else:
                valid = next(iter(principals)) if len(principals) == 1 else None
            if valid != identity:
                close(at)
                identity = valid
                if identity is not None:
                    begin = at + SECOND
    if begin is not None and identity is not None and begin < now:
        result.append(AuthContext(*identity, begin, now, "desktop-auth-chain-v1", False))
    return result


def read_auth_context(
    log_root: pathlib.Path, earliest: dt.datetime, now: dt.datetime, *, snapshot: DesktopSnapshot | None = None
) -> list[AuthContext]:
    """Read auth-only intervals once, for matching independent live anchors.

    This helper grants no usage ownership on its own. ``closed=False`` ends at
    the observed ``now`` and must not be extended to future responses.
    """
    earliest, now = _utc(earliest), _utc(now)
    if earliest >= now:
        return []
    contexts = (snapshot.auth if snapshot is not None else _auth(_events(pathlib.Path(log_root), now), now))
    return [AuthContext(item.account_key, item.organization_key,
                        max(item.starts_at, earliest), min(item.ends_at, now),
                        item.source, item.closed)
            for item in contexts
            if item.ends_at > earliest and item.starts_at < now]


def _sidecars(desktop_root: pathlib.Path) -> dict[tuple[str, str, str], set[str]]:
    result: dict[tuple[str, str, str], set[str]] = defaultdict(set)
    for file in desktop_root.glob("*/claude-code-sessions/*/*/*.json"):
        account, organization = _canonical(file.parent.parent.name), _canonical(file.parent.name)
        if account is None or organization is None:
            continue
        with file.open(encoding="utf-8-sig") as stream:
            item = json.load(stream)
        if not isinstance(item, dict):
            raise ValueError("Invalid Desktop session metadata.")
        host = _host(item.get("sessionId"))
        if host is None:
            continue
        prior = item.get("priorCliSessionIds") or []
        if not isinstance(prior, list):
            raise ValueError("Invalid Desktop prior-session metadata.")
        for value in [item.get("cliSessionId"), *prior]:
            if session := _canonical(value):
                result[(_key(account), _key(organization), host)].add(session)
    return dict(result)


@dataclass(frozen=True)
class DesktopSnapshot:
    """Common facts of one pass at one ``now``, never reused by a later pass."""
    events: list[_Event]
    auth: list[AuthContext]
    sidecars: dict[tuple[str, str, str], set[str]]
    process: tuple[list[dt.datetime], list[dt.datetime], list[dt.datetime]]


def read_desktop_snapshot(
    log_root: pathlib.Path, desktop_root: pathlib.Path, now: dt.datetime, *, cache: dict | None = None
) -> DesktopSnapshot:
    """Read every input once for one pass at ``now``.

    ``cache`` is an optional dict the caller keeps for its own process. It
    maps a log page to (version, parsed facts) and is reused only while the
    page's open handle reports the same reliable version (volume, file id,
    ChangeTime, LastWriteTime, length) that it had before and after the full
    read. Each read keeps only the pages it found. It costs about 56 bytes per
    distinct stamped second plus a few hundred per evidence line; no line
    text. Sidecars are always reread.
    """
    now = _utc(now)
    process = ([], [], [])
    events = _events(pathlib.Path(log_root), now, process, cache)
    # Each page contributes a sorted run, so sorting the runs is a cheap merge.
    instants, starts, quits = (list(dict.fromkeys(sorted(items))) for items in process)
    return DesktopSnapshot(events, _auth(events, now), _sidecars(pathlib.Path(desktop_root)),
                           (instants, starts, quits))


def read_run_evidence(
    log_root: pathlib.Path,
    desktop_root: pathlib.Path,
    earliest: dt.datetime,
    now: dt.datetime,
    *, snapshot: DesktopSnapshot | None = None,
) -> list[RunEvidence]:
    """Return only closed, identity-corroborated native Desktop runs.

    A dated host-to-CLI mapping wins over current/prior sidecar ambiguity, but
    must itself be referenced in that account AND organization's sidecar. A
    unique sidecar can resolve a mapping only when warm/init and closure also
    independently corroborate the run. Open runs produce no intervals here.
    """
    earliest, now = _utc(earliest), _utc(now)
    if earliest >= now:
        return []
    if snapshot is None:
        events = _events(pathlib.Path(log_root), now)
        contexts = _auth(events, now)
        sidecars = _sidecars(pathlib.Path(desktop_root))
    else:
        events, contexts, sidecars = snapshot.events, snapshot.auth, snapshot.sidecars
    hosts: dict[str, list[_Event]] = defaultdict(list)
    for event in events:
        if event.kind in ("ready", "end", "map"):
            hosts[event.value[0]].append(event)
    result: set[RunEvidence] = set()
    for context in contexts:
        for host, timeline in hosts.items():
            candidates = sidecars.get((context.account_key, context.organization_key, host), set())
            if not candidates:
                continue
            for ready in (item for item in timeline if item.kind == "ready"
                          and context.starts_at <= item.at < context.ends_at):
                exits = [item.at for item in timeline if item.kind == "end" and item.at > ready.at]
                closures = ([min(exits)] if exits else [])
                if context.closed:
                    closures.append(context.ends_at)
                if not closures:
                    continue
                end = min(*closures, now)
                previous_end = max((item.at for item in timeline
                                    if item.kind == "end" and item.at <= ready.at),
                                   default=context.starts_at - SECOND)
                mappings: dict[dt.datetime, set[str]] = defaultdict(set)
                for item in timeline:
                    if (item.kind == "map" and max(previous_end, context.starts_at) <= item.at < end):
                        mappings[item.at].add(item.value[1])
                before = [(at, values) for at, values in mappings.items() if at <= ready.at]
                points = ([(max(before)[0], max(before)[1])] if before else [])
                points += sorted((at, values) for at, values in mappings.items() if at > ready.at)
                distinct_points: list[tuple[dt.datetime, set[str]]] = []
                for point in points:
                    if not distinct_points or point[1] != distinct_points[-1][1]:
                        distinct_points.append(point)
                points = distinct_points
                if not points and len(candidates) == 1:
                    points = [(ready.at, candidates)]
                for index, (mapped_at, values) in enumerate(points):
                    if len(values) != 1:
                        continue
                    session = next(iter(values))
                    if session not in candidates:
                        continue
                    start = max(ready.at + SECOND, mapped_at + SECOND,
                                context.starts_at, earliest)
                    stop = min(end, points[index + 1][0] if index + 1 < len(points) else end)
                    if start < stop:
                        result.add(RunEvidence(session, context.account_key, start, stop,
                                               "desktop-bounded-run-chain-v1"))
    # Repeated init notifications for the same finite run can overlap. Return
    # their union only within one account; cross-account overlaps stay unresolved.
    combined: list[RunEvidence] = []
    for item in sorted(result, key=lambda value: (value.session_id, value.account_key, value.starts_at, value.ends_at)):
        if (combined and (combined[-1].session_id, combined[-1].account_key) == (item.session_id, item.account_key)
                and item.starts_at <= combined[-1].ends_at):
            prior = combined[-1]
            combined[-1] = RunEvidence(prior.session_id, prior.account_key, prior.starts_at,
                                      max(prior.ends_at, item.ends_at), prior.source)
        else:
            combined.append(item)
    return sorted(combined, key=lambda item: (item.starts_at, item.ends_at, item.session_id))


def _same_process_end(at, instants, breaks, starts, quits):
    """Last log instant of the Desktop process that logged ``at``.

    The process ends at the line before the next "Starting app" line, at a
    quit line, or before a silence longer than HEARTBEAT_GAP (which also
    covers a missing rotated log page). Returns None when ``at`` is not a
    logged instant.
    """
    index = bisect.bisect_left(instants, at)
    if index >= len(instants) or instants[index] != at:
        return None
    position = bisect.bisect_left(breaks, index)
    last = instants[breaks[position]] if position < len(breaks) else instants[-1]
    restart = bisect.bisect_right(starts, at)
    if restart < len(starts) and starts[restart] <= last:
        # The new process's first line comes after this process's last one.
        previous = bisect.bisect_left(instants, starts[restart]) - 1
        last = min(last, instants[max(previous, index)])
    quit_index = bisect.bisect_left(quits, at)
    if quit_index < len(quits) and quits[quit_index] <= last:
        last = quits[quit_index]
    return last


def read_observed_context_evidence(
    log_root: pathlib.Path,
    desktop_root: pathlib.Path,
    earliest: dt.datetime,
    now: dt.datetime,
    sessions: set[str] | None = None,
    *, snapshot: DesktopSnapshot | None = None,
) -> list[RunEvidence]:
    """``desktop-auth-context-observed-v1``: a run whose end is not logged yet.

    All five conditions hold for every interval returned:
    1. it is Claude Desktop evidence and only ever used for claude-desktop
       responses (the caller selects those);
    2. it ends at the last log line of the same Desktop process, minus the
       second the log cannot resolve: min(last_line - 1 s, now); never the
       scan time;
    3. the log is continuous over it: no silence beyond HEARTBEAT_GAP (which
       also catches a missing rotated page), no app restart or quit, and it
       lies inside one auth context (no logout or account switch);
    4. its start is provable: a dated anchor inside that auth context -- a
       host -> CLI session mapping referenced by that account and
       organization's sidecar, or a warm/init line of a host whose CLI
       session no other account's sidecar names -- and no CLI process of the
       host can predate the sign-in: either the Desktop app itself started
       after the auth context began (its CLI processes run in the app's job
       and end with it), or the host's last event before the auth context
       is an end; a later remapping of the host, a new warm/init or its CLI
       process ending closes the interval;
    5. it is weaker than closed runs and response anchors (the caller uses
       it only when it agrees with them) and than session-owner (applied
       afterwards).
    An interval never starts before its own anchor, so a later login cannot
    reach back to earlier responses.
    """
    earliest, now = _utc(earliest), _utc(now)
    if earliest >= now:
        return []
    snapshot = snapshot or read_desktop_snapshot(log_root, desktop_root, now)
    events, contexts, sidecars = snapshot.events, snapshot.auth, snapshot.sidecars
    owners_of_session: dict[str, set[tuple[str, str]]] = defaultdict(set)
    for (account, organization, _host_id), listed in sidecars.items():
        for listed_session in listed:
            owners_of_session[listed_session].add((account, organization))
    instants, starts, quits = snapshot.process
    if not instants:
        return []
    starts_set = set(starts)
    breaks = [index for index in range(len(instants) - 1)
              if instants[index + 1] - instants[index] > HEARTBEAT_GAP
              or instants[index + 1] in starts_set]
    hosts: dict[str, list[_Event]] = defaultdict(list)
    for event in events:
        if event.kind in ("ready", "end", "map"):
            hosts[event.value[0]].append(event)
    result: set[RunEvidence] = set()
    for context in contexts:
        identity = (context.account_key, context.organization_key)
        for host, timeline in hosts.items():
            candidates = sidecars.get((context.account_key, context.organization_key, host), set())
            if not candidates:
                continue
            earlier = [item for item in timeline if item.at < context.starts_at]
            alive_at_sign_in = bool(earlier) and max(
                earlier, key=lambda item: (item.at, item.kind != "end")).kind != "end"
            anchors: list[tuple[dt.datetime, str]] = []
            for item in timeline:
                if not context.starts_at <= item.at < context.ends_at:
                    continue
                if item.kind == "map" and item.value[1] in candidates:
                    anchors.append((item.at, item.value[1]))
                elif (item.kind == "ready" and len(candidates) == 1
                      and owners_of_session.get(next(iter(candidates))) == {identity}):
                    anchors.append((item.at, next(iter(candidates))))
            for anchored_at, session in anchors:
                if sessions is not None and session not in sessions:
                    continue
                app_start = bisect.bisect_right(starts, anchored_at)
                fresh_app = app_start > 0 and starts[app_start - 1] >= context.starts_at
                if alive_at_sign_in and not fresh_app:
                    # A CLI process of this host may have been started under
                    # the previous sign-in and still be running.
                    continue
                last = _same_process_end(anchored_at, instants, breaks, starts, quits)
                if last is None:
                    continue
                start = max(anchored_at + SECOND, context.starts_at, earliest)
                stop = min(last - SECOND, now, context.ends_at)
                for item in timeline:
                    if start <= item.at < stop and (
                            item.kind in ("end", "ready")
                            or (item.kind == "map" and item.value[1] != session)):
                        stop = item.at
                        break
                if start < stop:
                    result.add(RunEvidence(session, context.account_key, start, stop, OBSERVED_SOURCE))
    combined: list[RunEvidence] = []
    for item in sorted(result, key=lambda value: (value.session_id, value.account_key, value.starts_at, value.ends_at)):
        if (combined and (combined[-1].session_id, combined[-1].account_key) == (item.session_id, item.account_key)
                and item.starts_at <= combined[-1].ends_at):
            prior = combined[-1]
            combined[-1] = RunEvidence(prior.session_id, prior.account_key, prior.starts_at,
                                      max(prior.ends_at, item.ends_at), prior.source)
        else:
            combined.append(item)
    return sorted(combined, key=lambda item: (item.starts_at, item.ends_at, item.session_id))
