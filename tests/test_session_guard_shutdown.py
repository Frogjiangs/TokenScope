"""Cross-platform unit tests for TokenScope-SessionGuard.py SM_SHUTTINGDOWN handling.

Runs on both Linux (Explorer cluster) and Windows using only Python stdlib.
Never launches real TokenScope services or touches user data.
"""
from contextlib import closing, contextmanager
import ctypes
from datetime import datetime, timedelta, timezone
import importlib.util
import itertools
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import types

REPO_ROOT = Path(__file__).resolve().parent.parent
GUARD_SOURCE = REPO_ROOT / "deployment" / "TokenScope-SessionGuard.py"
JOURNAL_SCHEMA = """create table if not exists service_runs(
    run_id text primary key, started_at text not null, last_heartbeat_at text not null,
    stopped_at text, stop_reason text, process_id integer not null, app_version text,
    launch_context text)"""
SERVICE_PID = 4201
_module_counter = itertools.count(1)


class _DummyFn:
    argtypes = None
    restype = None


class _FakeKernel:
    def __init__(self):
        self.OpenProcess = _DummyFn()
        self.QueryFullProcessImageNameW = _DummyFn()
        self.WaitForSingleObject = _DummyFn()
        self.GetExitCodeProcess = _DummyFn()
        self.CloseHandle = _DummyFn()


class _FakeUser32:
    def __init__(self, responses):
        self._responses = list(responses)
        self.calls = []
        # The guard sets argtypes and restype on it. A function takes them, a bound method does not.
        self.GetSystemMetrics = lambda index: self._get_system_metrics(index)

    def _get_system_metrics(self, index):
        self.calls.append(index)
        if not self._responses:
            return 0
        if len(self._responses) == 1:
            return self._responses[0]
        return self._responses.pop(0)


@contextmanager
def _windows_shims(user32_stub):
    saved_msvcrt = sys.modules.get("msvcrt")
    saved_windll = getattr(ctypes, "WinDLL", None)
    saved_wintypes = sys.modules.get("ctypes.wintypes")
    added_wintypes_attr = not hasattr(ctypes, "wintypes")

    fake_kernel = _FakeKernel()

    def fake_windll(name, **kwargs):
        if name.lower() == "user32":
            return user32_stub
        return fake_kernel

    if saved_msvcrt is None:
        fake_msvcrt = types.ModuleType("msvcrt")
        fake_msvcrt.LK_NBLCK = 2
        fake_msvcrt.LK_UNLCK = 0
        fake_msvcrt.locking = lambda *args, **kwargs: None
        sys.modules["msvcrt"] = fake_msvcrt

    if saved_wintypes is None:
        fake_wintypes = types.ModuleType("ctypes.wintypes")
        fake_wintypes.DWORD = ctypes.c_uint32
        fake_wintypes.BOOL = ctypes.c_int
        fake_wintypes.HANDLE = ctypes.c_void_p
        fake_wintypes.LPWSTR = ctypes.c_wchar_p
        sys.modules["ctypes.wintypes"] = fake_wintypes
        ctypes.wintypes = fake_wintypes

    ctypes.WinDLL = fake_windll
    try:
        yield
    finally:
        if saved_windll is None:
            delattr(ctypes, "WinDLL")
        else:
            ctypes.WinDLL = saved_windll
        if saved_msvcrt is None:
            sys.modules.pop("msvcrt", None)
        if saved_wintypes is None:
            sys.modules.pop("ctypes.wintypes", None)
            if added_wintypes_attr and hasattr(ctypes, "wintypes"):
                delattr(ctypes, "wintypes")


class _FakeClock:
    def __init__(self, on_sleep=None):
        self.now = 1000.0
        self.sleeps = []
        self._on_sleep = on_sleep

    def monotonic(self):
        return self.now

    def sleep(self, seconds):
        self.sleeps.append(seconds)
        self.now += seconds
        if self._on_sleep is not None:
            self._on_sleep(len(self.sleeps), seconds)


class _GuardFixture:
    def __init__(self, root):
        self.root = Path(root)
        self.data = self.root / "data"
        self.data.mkdir()
        (self.root / "app-current").mkdir()
        (self.root / "app-current" / "TokenScope.dll").write_text("fixture", encoding="utf-8")
        (self.root / "Start-TokenScope.ps1").write_text("# fixture launcher\n", encoding="utf-8")
        self.guard_path = self.root / GUARD_SOURCE.name
        self.guard_path.write_bytes(GUARD_SOURCE.read_bytes())
        self.journal = self.data / "runtime-journal.db"
        self.status = self.data / "startup-status.json"
        self.log = self.data / "session-guard.jsonl"
        self.hold = self.data / "session-guard.hold"
        self._ticks = itertools.count(1)

    def add_run(self, pid, context="isolated"):
        at = (datetime(2026, 12, 26, tzinfo=timezone.utc) + timedelta(seconds=next(self._ticks))).isoformat()
        with closing(sqlite3.connect(self.journal)) as db:
            db.execute(JOURNAL_SCHEMA)
            db.execute(
                "insert into service_runs values(?,?,?,null,null,?,?,?)",
                (f"run-{pid}-{at}", at, at, pid, "fixture", context),
            )
            db.commit()

    def write_status(self, pid):
        self.status.write_text(
            json.dumps({"lastSuccess": {"isolatedInstance": True, "outcome": "ready", "serviceProcessId": pid}}),
            encoding="utf-8",
        )

    def own(self, pid):
        self.add_run(pid)
        self.write_status(pid)
        return pid

    def events(self):
        if not self.log.exists():
            return []
        return [json.loads(line) for line in self.log.read_text(encoding="utf-8").splitlines()]

    def load(self, user32_stub):
        with _windows_shims(user32_stub):
            spec = importlib.util.spec_from_file_location(
                f"tokenscope_session_guard_test_{next(_module_counter)}", self.guard_path
            )
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
        return module


def test_sustained_shutdown_does_not_relaunch():
    """When SM_SHUTTINGDOWN stays non-zero, guard waits up to limit and exits without relaunching."""
    with tempfile.TemporaryDirectory(prefix="ts-guard-shutdown-") as folder:
        fix = _GuardFixture(folder)
        fix.own(SERVICE_PID)
        user32 = _FakeUser32([1])  # stays 1 (shutting down)
        guard = fix.load(user32)
        clock = _FakeClock()
        relaunch_calls = 0

        def fake_recover():
            nonlocal relaunch_calls
            relaunch_calls += 1
            return 0

        outcomes = [0]

        def fake_wait(pid):
            return outcomes.pop(0)

        guard.time = clock
        guard.wait_for_service = fake_wait
        guard.recover = fake_recover

        guard.supervise(SERVICE_PID)
        events = [row["event"] for row in fix.events()]
        assert relaunch_calls == 0, f"guard relaunched during shutdown: calls={relaunch_calls}, events={events}"
        assert events == ["unexpected_exit", "shutting_down"], events
        assert clock.sleeps == [2] + [1] * guard.SHUTDOWN_WAIT_LIMIT, len(clock.sleeps)
        assert user32.calls and all(metric == 0x2000 for metric in user32.calls), user32.calls


def test_cancelled_shutdown_recovers_once_metric_clears():
    """When SM_SHUTTINGDOWN returns 1 for 3 polls then clears to 0, guard recovers the service."""
    with tempfile.TemporaryDirectory(prefix="ts-guard-cancel-") as folder:
        fix = _GuardFixture(folder)
        fix.own(SERVICE_PID)
        user32 = _FakeUser32([1, 1, 1, 0])  # shutdown in progress for 3 s, then cancelled
        guard = fix.load(user32)
        clock = _FakeClock()
        recovered_pids = []

        def fake_recover():
            new_pid = 5100 + len(recovered_pids)
            recovered_pids.append(new_pid)
            fix.own(new_pid)
            return 0

        outcomes = [0, None]  # first service exits during WM_QUERYENDSESSION; second exits cleanly via pause

        def fake_wait(pid):
            return outcomes.pop(0)

        guard.time = clock
        guard.wait_for_service = fake_wait
        guard.recover = fake_recover

        guard.supervise(SERVICE_PID)
        events = [row["event"] for row in fix.events()]
        assert recovered_pids == [5100], recovered_pids
        assert events == ["unexpected_exit", "recovered", "paused"], events
        assert clock.sleeps == [2, 1, 1, 1], clock.sleeps
        assert user32.calls == [0x2000, 0x2000, 0x2000, 0x2000], user32.calls


def test_late_cancel_still_recovers():
    """The user may look at what blocks the shutdown for minutes and cancel then."""
    with tempfile.TemporaryDirectory(prefix="ts-guard-late-") as folder:
        fix = _GuardFixture(folder)
        fix.own(SERVICE_PID)
        user32 = _FakeUser32([1] * 300 + [0])
        guard = fix.load(user32)
        clock = _FakeClock()
        started = []

        def fake_recover():
            started.append(fix.own(5300))
            return 0

        outcomes = [0, None]
        guard.time = clock
        guard.wait_for_service = lambda pid: outcomes.pop(0)
        guard.recover = fake_recover

        guard.supervise(SERVICE_PID)
        events = [row["event"] for row in fix.events()]
        assert started == [5300], events
        assert events == ["unexpected_exit", "recovered", "paused"], events
        assert clock.sleeps == [2] + [1] * 300, len(clock.sleeps)
        assert len(user32.calls) == 301 and all(metric == 0x2000 for metric in user32.calls), len(user32.calls)


def test_watch_sets_late_shutdown_priority():
    """--watch lowers Windows shutdown priority to 0x100 so guard outlives default-tier blockers."""
    with tempfile.TemporaryDirectory(prefix="ts-guard-prio-") as folder:
        fix = _GuardFixture(folder)
        fix.own(SERVICE_PID)
        guard = fix.load(_FakeUser32([0]))
        prio_calls = []
        supervised = []
        guard.job_flags = lambda: 0
        guard.kernel.SetProcessShutdownParameters = lambda level, flags: prio_calls.append((level, flags)) or 1
        guard.supervise = lambda pid: supervised.append(pid)
        saved_argv = sys.argv
        sys.argv = [str(fix.guard_path), "--watch", str(SERVICE_PID)]
        try:
            assert guard.main() == 0
        finally:
            sys.argv = saved_argv
        assert prio_calls == [(0x100, 0)], prio_calls
        assert supervised == [SERVICE_PID], supervised


def test_hold_during_shutdown_wait_stops_without_relaunch():
    """A hold file placed during SM_SHUTTINGDOWN wait prevents relaunch even if shutdown cancels."""
    with tempfile.TemporaryDirectory(prefix="ts-guard-hold-") as folder:
        fix = _GuardFixture(folder)
        fix.own(SERVICE_PID)
        user32 = _FakeUser32([1, 1, 0])
        guard = fix.load(user32)

        def on_sleep(count, _seconds):
            if count == 2:  # during first 1 s shutdown poll sleep
                fix.hold.touch()

        clock = _FakeClock(on_sleep=on_sleep)
        relaunch_calls = 0

        def fake_recover():
            nonlocal relaunch_calls
            relaunch_calls += 1
            return 0

        guard.time = clock
        guard.wait_for_service = lambda pid: 0
        guard.recover = fake_recover

        guard.supervise(SERVICE_PID)
        events = [row["event"] for row in fix.events()]
        assert relaunch_calls == 0, relaunch_calls
        assert events == ["unexpected_exit", "handoff"], events
        assert clock.sleeps == [2, 1], clock.sleeps


def test_normal_crash_has_no_extra_shutdown_sleep():
    """When SM_SHUTTINGDOWN is 0, normal crash recovery has zero extra sleeps."""
    with tempfile.TemporaryDirectory(prefix="ts-guard-normal-") as folder:
        fix = _GuardFixture(folder)
        fix.own(SERVICE_PID)
        user32 = _FakeUser32([0])
        guard = fix.load(user32)
        clock = _FakeClock()

        def fake_recover():
            fix.own(5200)
            return 0

        outcomes = [31, None]
        guard.time = clock
        guard.wait_for_service = lambda pid: outcomes.pop(0)
        guard.recover = fake_recover

        guard.supervise(SERVICE_PID)
        events = [row["event"] for row in fix.events()]
        assert events == ["unexpected_exit", "recovered", "paused"], events
        assert clock.sleeps == [2], clock.sleeps
        assert user32.calls == [0x2000], user32.calls


def main():
    tests = [
        test_sustained_shutdown_does_not_relaunch,
        test_cancelled_shutdown_recovers_once_metric_clears,
        test_late_cancel_still_recovers,
        test_watch_sets_late_shutdown_priority,
        test_hold_during_shutdown_wait_stops_without_relaunch,
        test_normal_crash_has_no_extra_shutdown_sleep,
    ]
    for fn in tests:
        fn()
        print("PASS", fn.__name__)
    print(f"RESULT total={len(tests)} passed={len(tests)} failed=0")
    return 0


if __name__ == "__main__":
    sys.exit(main())
