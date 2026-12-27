"""Boundary tests for TokenScope-SessionGuard.py (Windows, standard library only).

Each case runs a byte-for-byte copy of the guard inside a fresh temporary
installation, so its ROOT, data folder, journal, ready receipt, hold file and
lock all live there. Nothing here starts the real service, a listener, a
network call, autostart or (unless --with-powershell is given) PowerShell,
reads user data, or opens any process except this test's own children.

The guard source is never rewritten. Test seams are module globals replaced by
name through inject(), which refuses names the guard does not define. The
executable identity check stays the production comparison: the fake service is
this Python interpreter, passed through the guard's own expected_image
parameter, and the identity tests prove the default still refuses any process
that is not ROOT\\dotnet\\dotnet.exe.

Run:  python test_session_guard.py [--with-powershell]
--with-powershell keeps the guard's real recover() in the end-to-end case,
which starts hidden Windows PowerShell on the fixture launcher (opt-in only).
"""
from contextlib import closing, contextmanager
from datetime import datetime, timedelta, timezone
import importlib.util
import itertools
import json
import msvcrt
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
import traceback
from types import SimpleNamespace

SCRIPT=Path(__file__).with_name("TokenScope-SessionGuard.py")
# Other fixture scripts import SCRIPT, WORKER and LAUNCHER: keep names and text.
WORKER=r"""
from pathlib import Path
import sqlite3, time, os, sys, json
root=Path.cwd()
db=sqlite3.connect(root/'data/runtime-journal.db')
db.execute("create table if not exists service_runs(process_id,started_at,stopped_at,stop_reason,launch_context)")
pid=os.getpid()
db.execute("insert into service_runs values(?,?,null,null,'isolated')",(pid,time.time()))
db.commit()
(root/'data/startup-status.json').write_text(json.dumps(dict(lastSuccess=dict(isolatedInstance=True,outcome='ready',serviceProcessId=pid))))
if sys.argv[1]=='fail':
    for _ in range(200):
        f=root/'data/session-guard.jsonl'
        if f.exists() and 'watching' in f.read_text():
            time.sleep(.8)
            sys.exit(31)
        time.sleep(.1)
    sys.exit(32)
time.sleep(1.8)
db.execute("update service_runs set stopped_at=1,stop_reason='exit' where process_id=?",(pid,))
db.commit()
"""
LAUNCHER=r"""
param([switch]$Background,[switch]$IsolatedInstance)
if(-not ($Background -and $IsolatedInstance)){exit 48}
Start-Process -FilePath $env:GUARD_PYTHON -ArgumentList '-IB worker.py end' -WorkingDirectory $PSScriptRoot -WindowStyle Hidden
$until=(Get-Date).AddSeconds(6)
do{
 Start-Sleep -Milliseconds 100
 $r=Get-Content "$PSScriptRoot\data\startup-status.json" -Raw|ConvertFrom-Json
 if($r.lastSuccess.serviceProcessId -ne $env:OLD_PID){exit 0}
}while((Get-Date) -lt $until)
exit 49
"""
HARNESS = r'''"""Test-layer entry for the verbatim TokenScope-SessionGuard.py beside it.

Explicit seams only; the guard source is not modified:
  * the fake service's executable identity, through the guard's own
    expected_image parameter of wait_for_service;
  * spawn_guard re-enters through this file, so the detached watcher keeps it;
  * unless TOKENSCOPE_GUARD_TEST_LAUNCHER=powershell, recover() is a Python
    stand-in for "Start-TokenScope.ps1 -Background -IsolatedInstance".
"""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import time

HERE = Path(__file__).resolve()
spec = importlib.util.spec_from_file_location(
    "tokenscope_session_guard", HERE.with_name("TokenScope-SessionGuard.py"))
guard = importlib.util.module_from_spec(spec)
spec.loader.exec_module(guard)
FAKE_SERVICE_IMAGE = Path(getattr(sys, "_base_executable", "") or sys.executable)
watch_service = guard.wait_for_service


def wait_for_fake_service(pid):
    return watch_service(pid, expected_image=FAKE_SERVICE_IMAGE)


def relaunch_fake_service():
    old = os.environ["OLD_PID"]
    subprocess.Popen([sys.executable, "-IB", "worker.py", "end"], cwd=guard.ROOT,
                     creationflags=subprocess.CREATE_NO_WINDOW, stdin=subprocess.DEVNULL,
                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    until = time.monotonic() + 6
    while time.monotonic() < until:
        time.sleep(0.1)
        try:
            receipt = json.loads((guard.DATA / "startup-status.json").read_text("utf-8-sig"))
            if str(receipt["lastSuccess"]["serviceProcessId"]) != old:
                return 0
        except (OSError, ValueError, KeyError, TypeError):
            pass
    return 49


guard.wait_for_service = wait_for_fake_service
guard.__file__ = str(HERE)
if os.environ.get("TOKENSCOPE_GUARD_TEST_LAUNCHER") != "powershell":
    guard.recover = relaunch_fake_service

try:
    code = guard.main()
except Exception as error:  # same wrapper as the guard's own __main__ block
    guard.log("guard_error", kind=type(error).__name__)
    code = 1
sys.exit(code)
'''
JOURNAL_SCHEMA = """create table if not exists service_runs(
    run_id text primary key, started_at text not null, last_heartbeat_at text not null,
    stopped_at text, stop_reason text, process_id integer not null, app_version text,
    launch_context text)"""
FAKE_SERVICE_IMAGE = Path(getattr(sys, "_base_executable", "") or sys.executable)
SERVICE = 4101  # the PID the in-process cases watch; fakes never open it
_modules = itertools.count()


# ---------------------------------------------------------------- fixture ---

class GuardInstall:
    """A disposable TokenScope installation holding a verbatim guard copy."""

    def __init__(self, root):
        self.root = Path(root)
        self.data = self.root / "data"
        self.data.mkdir()
        (self.root / "app-current").mkdir()
        self.app = self.root / "app-current" / "TokenScope.dll"
        self.app.write_text("fixture", encoding="utf-8")
        self.launcher = self.root / "Start-TokenScope.ps1"
        self.launcher.write_text(LAUNCHER, encoding="utf-8")
        self.guard = self.root / SCRIPT.name
        self.guard.write_bytes(SCRIPT.read_bytes())
        self.harness = self.root / "guard_harness.py"
        self.harness.write_text(HARNESS, encoding="utf-8")
        (self.root / "worker.py").write_text(WORKER, encoding="utf-8")
        self.log = self.data / "session-guard.jsonl"
        self.hold = self.data / "session-guard.hold"
        self.journal = self.data / "runtime-journal.db"
        self.status = self.data / "startup-status.json"
        self._ticks = itertools.count(1)

    def load(self):
        """Import the verbatim copy in-process; every path it uses is in this installation."""
        assert self.guard.read_bytes() == SCRIPT.read_bytes(), "guard copy is not verbatim"
        spec = importlib.util.spec_from_file_location(
            f"tokenscope_session_guard_fixture_{next(_modules)}", self.guard)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        root = self.root.resolve()
        assert module.ROOT == root, module.ROOT
        for path in (module.DATA, module.LOG, module.HOLD, module.JOURNAL, module.APP, module.LAUNCHER):
            assert path.is_relative_to(root), path
        return module

    def _now(self):
        moment = datetime(2026, 12, 16, tzinfo=timezone.utc) + timedelta(seconds=next(self._ticks))
        return moment.isoformat()

    def create_journal(self):
        with closing(sqlite3.connect(self.journal)) as db:
            db.execute(JOURNAL_SCHEMA)
            db.commit()

    def add_run(self, pid, context="isolated"):
        """Record a service start the way RuntimeJournal.StartRunAsync does."""
        self.create_journal()
        at = self._now()
        with closing(sqlite3.connect(self.journal)) as db:
            db.execute("insert into service_runs values(?,?,?,null,null,?,?,?)",
                       (f"run-{pid}-{at}", at, at, pid, "fixture", context))
            db.commit()

    def stop_run(self, pid, reason="exit"):
        """Record the clean stop StopRunAsync writes before the service exits."""
        with closing(sqlite3.connect(self.journal)) as db:
            db.execute("update service_runs set stopped_at=?, stop_reason=? "
                       "where process_id=? and stopped_at is null", (self._now(), reason, pid))
            db.commit()

    def write_status(self, pid, isolated=True, outcome="ready"):
        """Write the launcher's ready receipt (startup-status.json lastSuccess)."""
        receipt = {"lastSuccess": {"isolatedInstance": isolated, "outcome": outcome, "serviceProcessId": pid}}
        self.status.write_text(json.dumps(receipt), encoding="utf-8")

    def own(self, pid):
        """Make pid the ready, isolated service this installation launched."""
        self.add_run(pid)
        self.write_status(pid)
        return pid

    def events(self):
        if not self.log.exists():
            return []
        return [json.loads(line) for line in self.log.read_text(encoding="utf-8").splitlines()]


@contextmanager
def installation():
    with tempfile.TemporaryDirectory(prefix="token guard test ") as folder:
        yield GuardInstall(folder)


def inject(guard, **seams):
    """Replace named guard globals for this test only; refuse names it does not define."""
    for name, value in seams.items():
        if not hasattr(guard, name):
            raise AssertionError(f"guard has no global named {name!r}")
        setattr(guard, name, value)


class FakeClock:
    """Stands in for the guard's `time` module: backoff sleeps return at once
    and advance a scripted monotonic clock."""

    def __init__(self, now=1000.0):
        self.now = now
        self.sleeps = []
        self.during_sleep = lambda: None

    def monotonic(self):
        return self.now

    def sleep(self, seconds):
        self.sleeps.append(seconds)
        self.now += seconds
        self.during_sleep()


class FakeLauncher:
    """Stands in for recover(). Like Start-TokenScope.ps1 -Background
    -IsolatedInstance it records a new run and ready receipt, or returns the
    launcher's failure code."""

    def __init__(self, install, result=0, context="isolated"):
        self.install = install
        self.result = result
        self.context = context
        self.calls = 0
        self.started = []

    def __call__(self):
        self.calls += 1
        if self.result:
            return self.result
        pid = 5000 + self.calls
        self.install.add_run(pid, self.context)
        self.install.write_status(pid)
        self.started.append(pid)
        return 0


class Scenario:
    """One supervise() run of a fresh verbatim guard. Seams: `time`
    (FakeClock), `wait_for_service` (scripted outcomes) and `recover`
    (FakeLauncher). Journal, receipt, hold-file and file-stamp checks are real."""

    def __init__(self, install, outcomes, launcher=None, during_sleep=None):
        self.install = install
        self.outcomes = list(outcomes)
        self.watched = []
        self.clock = FakeClock()
        if during_sleep:
            self.clock.during_sleep = lambda: during_sleep(install, self.watched[-1])
        self.launcher = launcher or FakeLauncher(install)
        self.guard = install.load()
        inject(self.guard, time=self.clock, wait_for_service=self.watch, recover=self.launcher)

    def watch(self, pid):
        self.watched.append(pid)
        if not self.outcomes:
            raise AssertionError(f"guard watched {pid} after its scripted outcomes ended")
        return self.outcomes.pop(0)(self, pid)

    def run(self, pid=SERVICE):
        self.guard.supervise(pid)
        return [row["event"] for row in self.install.events()]


def exits(code, at=None, change=None):
    """Scripted outcome: while watched, `change` alters the installation; the
    service then ends with `code` at clock time `at`."""
    def outcome(scenario, pid):
        if at is not None:
            assert at >= scenario.clock.now, (at, scenario.clock.now)
            scenario.clock.now = at
        if change:
            change(scenario.install, pid)
        return code
    return outcome


# Changes a user, another launch or an update can make to the installation.
def pause(install, pid): install.hold.touch()
def user_exit(install, pid): install.stop_run(pid)
def other_launch(install, pid): install.add_run(pid + 100, "default")
def switch_release(install, pid): install.app.write_text("fixture release 2", encoding="utf-8")
def update_launcher(install, pid): install.launcher.write_text(LAUNCHER + "\n# updated\n", encoding="utf-8")


class ShortPolls:
    """Delegates to the guard's kernel32 but caps its 15 s WaitForSingleObject
    poll, calling on_timeout after each poll that timed out."""

    def __init__(self, kernel, on_timeout, cap_ms=50, limit=400):
        self._kernel = kernel
        self.on_timeout = on_timeout
        self.cap_ms = cap_ms
        self.limit = limit
        self.requested = []

    def WaitForSingleObject(self, handle, milliseconds):
        self.requested.append(milliseconds)
        if len(self.requested) > self.limit:
            raise AssertionError("guard kept polling")
        result = self._kernel.WaitForSingleObject(handle, min(milliseconds, self.cap_ms))
        if result == 258:
            self.on_timeout()
        return result

    def __getattr__(self, name):
        return getattr(self._kernel, name)


@contextmanager
def own_child(exit_code=31):
    """A child Python process of this test: reports its PID, exits with
    exit_code once its stdin closes. It is never terminated."""
    source = f"import os,sys;print(os.getpid(),flush=True);sys.stdin.read();sys.exit({exit_code})"
    child = subprocess.Popen([sys.executable, "-IB", "-c", source], stdin=subprocess.PIPE,
                             stdout=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        yield child, int(child.stdout.readline())
    finally:
        child.stdin.close()
        child.wait(timeout=10)
        child.stdout.close()


@contextmanager
def arguments(*argv):
    saved = sys.argv
    sys.argv = list(argv)
    try:
        yield
    finally:
        sys.argv = saved


@contextmanager
def environment(**values):
    saved = {name: os.environ.get(name) for name in values}
    os.environ.update(values)
    try:
        yield
    finally:
        for name, value in saved.items():
            if value is None:
                os.environ.pop(name, None)
            else:
                os.environ[name] = value


def raises(kind, action, *args):
    try:
        action(*args)
    except kind as error:
        return error
    raise AssertionError(f"expected {kind.__name__}")


# ------------------------------------------- identity check stays intact ---

def test_identity_check_refuses_other_executable():
    """PID reuse: the receipt and journal name a PID whose image is not this
    installation's dotnet.exe. The real check refuses; nothing relaunches."""
    with installation() as i, own_child() as (child, pid):
        (i.root / "dotnet").mkdir()
        (i.root / "dotnet" / "dotnet.exe").write_bytes(b"")  # a same-named file is not enough
        guard = i.load()
        launcher = FakeLauncher(i)
        # Bounded polls: an accepted identity fails the test instead of watching forever.
        inject(guard, recover=launcher, time=FakeClock(),
               kernel=ShortPolls(guard.kernel, on_timeout=lambda: None, limit=20))
        assert str(raises(ValueError, guard.wait_for_service, pid)) == "not this installation"
        i.own(pid)
        raises(ValueError, guard.supervise, pid)
        assert i.events() == [] and launcher.calls == 0 and child.poll() is None


def test_identity_seam_reads_real_exit_code():
    """Positive control for the seam the end-to-end harness uses."""
    with installation() as i, own_child(31) as (child, pid):
        guard = i.load()
        watch = guard.wait_for_service
        inject(guard, kernel=ShortPolls(guard.kernel, on_timeout=child.stdin.close))
        assert watch(pid, expected_image=FAKE_SERVICE_IMAGE) == 31
        rows = i.events()
        assert [(r["event"], r["service"], r["killOnClose"]) for r in rows] == [("watching", pid, False)]


# ---------------------------- never reopen when paused or ownership moved ---

def test_hold_stops_both_entry_points():
    with installation() as i:
        guard = i.load()
        i.own(SERVICE)
        i.hold.touch()
        called = []
        inject(guard, spawn_guard=lambda pid: called.append(("spawn", pid)) or 0,
               supervise=lambda pid: called.append(("supervise", pid)))
        for mode in ("--start", "--watch"):
            with arguments(str(i.guard), mode, str(SERVICE)):
                assert guard.main() == 0
        assert called == [] and not i.log.exists()
        assert not (i.data / ".session-guard.lock").exists()


def test_hold_before_supervise_is_silent():
    with installation() as i:
        i.own(SERVICE)
        i.hold.touch()
        s = Scenario(i, [])
        assert s.run() == [] and s.watched == [] and s.launcher.calls == 0


def test_pause_while_watching_neither_relaunches_nor_kills():
    """Real wait_for_service on a live child; the hold file appears between
    polls (poll shortened from 15 s). The service keeps running."""
    with installation() as i, own_child() as (child, pid):
        i.own(pid)
        guard = i.load()
        launcher, clock = FakeLauncher(i), FakeClock()
        polls = ShortPolls(guard.kernel, on_timeout=i.hold.touch)
        watch = guard.wait_for_service
        inject(guard, kernel=polls, time=clock, recover=launcher,
               wait_for_service=lambda p: watch(p, expected_image=FAKE_SERVICE_IMAGE))
        guard.supervise(pid)
        assert [r["event"] for r in i.events()] == ["watching", "paused"]
        assert launcher.calls == 0 and clock.sleeps == [] and polls.requested[0] == 15000
        assert child.poll() is None, "pausing must not end the service"


OWNERSHIP_LOST_BEFORE_WATCH = {
    "journal has no run": lambda i: (i.create_journal(), i.write_status(SERVICE)),
    "a later launch owns the journal": lambda i: (i.own(SERVICE), i.add_run(SERVICE + 100, "default")),
    "our run is not isolated": lambda i: (i.add_run(SERVICE, "default"), i.write_status(SERVICE)),
    "our run already recorded a stop": lambda i: (i.own(SERVICE), i.stop_run(SERVICE)),
    "receipt names another process": lambda i: (i.own(SERVICE), i.write_status(SERVICE + 100)),
    "receipt is not isolated": lambda i: (i.add_run(SERVICE), i.write_status(SERVICE, isolated=False)),
}


def test_ownership_lost_before_watch_never_relaunches():
    for name, setup in OWNERSHIP_LOST_BEFORE_WATCH.items():
        with installation() as i:
            setup(i)
            s = Scenario(i, [])
            assert s.run() == ["ownership_changed"], name
            assert s.watched == [] and s.launcher.calls == 0 and s.clock.sleeps == [], name


def test_missing_evidence_fails_closed():
    with installation() as i:  # no runtime journal
        i.write_status(SERVICE)
        s = Scenario(i, [])
        raises(sqlite3.OperationalError, s.guard.supervise, SERVICE)
        assert s.watched == [] and s.launcher.calls == 0
    with installation() as i:  # no ready receipt
        i.add_run(SERVICE)
        s = Scenario(i, [])
        raises(FileNotFoundError, s.guard.supervise, SERVICE)
        assert s.watched == [] and s.launcher.calls == 0


LOST_WHILE_WATCHED = {
    "user exit, clean code": (0, user_exit),
    "user exit, failing code": (1, user_exit),
    "another launch, then crash": (31, other_launch),
    "release switched, then crash": (31, switch_release),
    "launcher replaced, then crash": (31, update_launcher),
}


def test_ownership_lost_while_watched_never_relaunches():
    for name, (code, change) in LOST_WHILE_WATCHED.items():
        with installation() as i:
            s = Scenario(i, [exits(code, change=change)])
            assert s.run(i.own(SERVICE)) == ["closed_or_replaced"], name
            assert i.events()[-1]["exitCode"] == code, name
            assert s.launcher.calls == 0 and s.clock.sleeps == [], name


PAUSED_OR_HANDED_OFF = {
    "hold placed as the service died": (dict(change=pause), None, ["paused"], []),
    "hold placed during backoff": ({}, pause, ["unexpected_exit", "handoff"], [2]),
    "user exit recorded during backoff": ({}, user_exit, ["unexpected_exit", "handoff"], [2]),
    "another launch during backoff": ({}, other_launch, ["unexpected_exit", "handoff"], [2]),
    "release switched during backoff": ({}, switch_release, ["unexpected_exit", "handoff"], [2]),
    "launcher replaced during backoff": ({}, update_launcher, ["unexpected_exit", "handoff"], [2]),
}


def test_pause_or_handoff_never_relaunches():
    for name, (crash, during_sleep, expected, sleeps) in PAUSED_OR_HANDED_OFF.items():
        with installation() as i:
            s = Scenario(i, [exits(31, **crash)], during_sleep=during_sleep)
            assert s.run(i.own(SERVICE)) == expected, name
            assert s.launcher.calls == 0 and s.clock.sleeps == sleeps, name


def test_relaunch_never_adopts_foreign_service_or_retries_failed_launcher():
    with installation() as i:  # the launcher reused a non-isolated service
        s = Scenario(i, [exits(31)], launcher=FakeLauncher(i, context="default"))
        assert s.run(i.own(SERVICE)) == ["unexpected_exit", "recovered", "ownership_changed"]
        assert s.launcher.calls == 1 and s.watched == [SERVICE]
    with installation() as i:  # launcher failed, e.g. code-integrity refusal (exit 2)
        s = Scenario(i, [exits(31)], launcher=FakeLauncher(i, result=2))
        assert s.run(i.own(SERVICE)) == ["unexpected_exit", "launcher_failed"]
        assert i.events()[-1]["code"] == 2 and s.launcher.calls == 1 and s.clock.sleeps == [2]


def test_recover_starts_only_this_background_isolated_launcher():
    """The real recover() command, captured instead of run: no PowerShell starts."""
    class RecordingSubprocess:
        def __init__(self):
            self.calls = []

        def run(self, command, **options):
            self.calls.append((command, options))
            return SimpleNamespace(returncode=0)

        def __getattr__(self, name):
            return getattr(subprocess, name)

    leaky = ("CLAUDE_CONFIG_DIR", "T3CODE_HOME", "CODEX_HOME", "TOKENSCOPE_ENDPOINT_FILE", "TOKENSCOPE_BROWSER_PATH")
    with installation() as i:
        guard = i.load()
        recorder = RecordingSubprocess()
        inject(guard, subprocess=recorder)
        with environment(**{name: r"C:\fixture\not-for-the-launcher" for name in leaky}):
            assert guard.recover() == 0
        [(command, options)] = recorder.calls
        shell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
        assert Path(command[0]) == shell
        assert Path(command[command.index("-File") + 1]) == i.launcher.resolve()
        assert {"-Background", "-IsolatedInstance", "-NoProfile"} <= set(command)
        assert command[command.index("-WindowStyle") + 1] == "Hidden" and "-SessionsRoot" not in command
        assert options["cwd"] == guard.ROOT and not set(leaky) & set(options["env"])
        assert options["creationflags"] & subprocess.CREATE_NO_WINDOW


# ------------------------------------------------- consecutive crash limit ---

def test_restart_limit_is_three_per_fifteen_minutes():
    with installation() as i:
        s = Scenario(i, [exits(31), exits(32), exits(33), exits(34)])
        assert s.run(i.own(SERVICE)) == ["unexpected_exit", "recovered"] * 3 + ["unexpected_exit", "restart_limit"]
        rows = i.events()
        assert s.launcher.calls == 3 and s.clock.sleeps == [2, 8, 30]
        assert s.watched == [SERVICE, 5001, 5002, 5003]
        assert [r["service"] for r in rows if r["event"] == "recovered"] == [5001, 5002, 5003]
        assert [r["exitCode"] for r in rows if r["event"] == "unexpected_exit"] == [31, 32, 33, 34]


def test_restart_window_slides_at_exactly_fifteen_minutes():
    with installation() as i:  # fourth crash 900 s after the first: oldest attempt expires
        s = Scenario(i, [exits(31, at=1000), exits(31, at=1500), exits(31, at=1600),
                         exits(31, at=1900), exits(31, at=1930)])
        assert s.run(i.own(SERVICE)) == ["unexpected_exit", "recovered"] * 4 + ["unexpected_exit", "restart_limit"]
        assert s.launcher.calls == 4 and s.clock.sleeps == [2, 8, 30, 30]
    with installation() as i:  # just inside the window: still limited
        s = Scenario(i, [exits(31, at=1000), exits(31, at=1500), exits(31, at=1600), exits(31, at=1899.999)])
        assert s.run(i.own(SERVICE)) == ["unexpected_exit", "recovered"] * 3 + ["unexpected_exit", "restart_limit"]
        assert s.launcher.calls == 3 and s.clock.sleeps == [2, 8, 30]


def test_crashes_far_apart_keep_recovering_with_reset_backoff():
    with installation() as i:
        crashes = [exits(31, at=1000 + 1000 * k) for k in range(5)]
        s = Scenario(i, crashes + [exits(0, change=user_exit)])
        assert s.run(i.own(SERVICE)) == ["unexpected_exit", "recovered"] * 5 + ["closed_or_replaced"]
        assert s.launcher.calls == 5 and s.clock.sleeps == [2] * 5


# ----------------------------------------------------------- end to end ---

def wait_until_guard_released(install, seconds=10):
    """The watcher holds data\\.session-guard.lock until it exits."""
    lock = install.data / ".session-guard.lock"
    deadline = time.monotonic() + seconds
    while True:
        with lock.open("a+b") as handle:
            handle.seek(0)
            try:
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            except OSError:
                pass
            else:
                msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
                return
        assert time.monotonic() < deadline, "guard still holds its lock"
        time.sleep(0.1)


def check(launcher="python"):
    """Real processes: the fake service exits 31, one detached guard (started
    twice) relaunches it, then stops at the replacement's recorded exit."""
    with tempfile.TemporaryDirectory(prefix="token guard test ") as folder:
        i = GuardInstall(folder)
        child = subprocess.Popen([sys.executable, "-IB", "worker.py", "fail"], cwd=i.root,
                                 creationflags=subprocess.CREATE_NO_WINDOW)
        env = {**os.environ, "GUARD_PYTHON": sys.executable, "OLD_PID": str(child.pid),
               "TOKENSCOPE_GUARD_TEST_LAUNCHER": launcher}
        for _ in range(40):
            if i.status.exists():
                break
            time.sleep(0.1)
        assert i.status.exists()
        for _ in range(2):
            subprocess.run([sys.executable, "-IB", str(i.harness), "--start", str(child.pid)],
                           cwd=i.root, env=env, check=True)
        for _ in range(160):
            if i.log.exists() and "closed_or_replaced" in i.log.read_text(encoding="utf-8"):
                break
            time.sleep(0.1)
        rows = i.events()
        print("   ", launcher, [(row["event"], row.get("exitCode")) for row in rows])
        assert [r["event"] for r in rows] == ["watching", "unexpected_exit", "recovered", "watching", "closed_or_replaced"]
        assert rows[1]["exitCode"] == 31 and rows[-1]["exitCode"] == 0 and child.wait(timeout=2) == 31
        assert rows[0]["service"] != rows[3]["service"] and len({r["guard"] for r in rows}) == 1
        wait_until_guard_released(i)
        assert i.guard.read_bytes() == SCRIPT.read_bytes()
        time.sleep(0.3)


TESTS = [
    test_identity_check_refuses_other_executable,
    test_identity_seam_reads_real_exit_code,
    test_hold_stops_both_entry_points,
    test_hold_before_supervise_is_silent,
    test_pause_while_watching_neither_relaunches_nor_kills,
    test_ownership_lost_before_watch_never_relaunches,
    test_missing_evidence_fails_closed,
    test_ownership_lost_while_watched_never_relaunches,
    test_pause_or_handoff_never_relaunches,
    test_relaunch_never_adopts_foreign_service_or_retries_failed_launcher,
    test_recover_starts_only_this_background_isolated_launcher,
    test_restart_limit_is_three_per_fifteen_minutes,
    test_restart_window_slides_at_exactly_fifteen_minutes,
    test_crashes_far_apart_keep_recovering_with_reset_backoff,
]


def main(argv):
    if not __debug__:
        raise SystemExit("run without -O: these checks use assert")
    sys.dont_write_bytecode = True
    launcher = "powershell" if "--with-powershell" in argv else "python"
    cases = [(test.__name__, test) for test in TESTS]
    cases.append((f"check (end to end, {launcher} relaunch)", lambda: check(launcher)))
    failed = []
    for name, test in cases:
        try:
            test()
        except Exception:
            failed.append(name)
            print("FAIL", name)
            traceback.print_exc()
        else:
            print("ok  ", name)
    print(f"{len(cases) - len(failed)} passed, {len(failed)} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
