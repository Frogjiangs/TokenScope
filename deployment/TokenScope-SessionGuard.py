"""Session-only recovery for a locally launched, isolated TokenScope instance.

Never start on login, never kill or attach to another installation. Watch the
original process handle (no PID polling). Only an unclean loss can be retried.
"""
import ctypes as c
from ctypes import wintypes as w
from collections import deque
from datetime import datetime, timezone
import json
import msvcrt
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import time


ROOT = Path(__file__).resolve().parent
DATA = ROOT / "data"
LOG = DATA / "session-guard.jsonl"
HOLD = DATA / "session-guard.hold"
JOURNAL = DATA / "runtime-journal.db"
APP = ROOT / "app-current" / "TokenScope.dll"
LAUNCHER = ROOT / "Start-TokenScope.ps1"
kernel = c.WinDLL("kernel32", use_last_error=True)
kernel.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]
kernel.OpenProcess.restype = w.HANDLE
kernel.QueryFullProcessImageNameW.argtypes = [w.HANDLE, w.DWORD, w.LPWSTR, c.POINTER(w.DWORD)]
kernel.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
kernel.WaitForSingleObject.restype = w.DWORD
kernel.GetExitCodeProcess.argtypes = [w.HANDLE, c.POINTER(w.DWORD)]
kernel.CloseHandle.argtypes = [w.HANDLE]
SM_SHUTTINGDOWN = 0x2000
SHUTDOWN_POLL_SECONDS = 1
# Windows shows what blocks a shutdown until the user decides. A real shutdown ends this process as well.
SHUTDOWN_WAIT_LIMIT = 600
user32 = c.WinDLL("user32", use_last_error=True)
user32.GetSystemMetrics.argtypes = [c.c_int]
user32.GetSystemMetrics.restype = c.c_int


def is_shutting_down():
    return bool(user32.GetSystemMetrics(SM_SHUTTINGDOWN))


def log(event, **fields):
    row = dict(at=datetime.now(timezone.utc).isoformat(), guard=os.getpid(), event=event, **fields)
    with LOG.open("a", encoding="utf-8") as f:
        f.write(json.dumps(row, separators=(",", ":")) + "\n")


def belongs_to_job(pid):
    # Query the actual caller, not this helper (which may already have
    # been detached by its launcher). NULL means any enclosing job.
    handle = kernel.OpenProcess(0x1000, False, pid)
    if not handle:
        raise c.WinError(c.get_last_error())
    try:
        member = w.BOOL()
        if not kernel.IsProcessInJob(handle, None, c.byref(member)):
            raise c.WinError(c.get_last_error())
        return bool(member.value)
    finally:
        kernel.CloseHandle(handle)


def job_flags():
    if not belongs_to_job(os.getpid()):
        return 0
    # JOBOBJECT_EXTENDED_LIMIT_INFORMATION: two LARGE_INTEGERs then LimitFlags.
    raw = c.create_string_buffer(144 if c.sizeof(w.HANDLE) == 8 else 112)
    if not kernel.QueryInformationJobObject(None, 9, raw, len(raw), None):
        raise c.WinError(c.get_last_error())
    return int.from_bytes(raw[16:20], "little")


def spawn_guard(pid):
    flags = job_flags()
    creation = subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.CREATE_NO_WINDOW
    if flags & 0x2000:  # KILL_ON_JOB_CLOSE. Only detach when the owner explicitly allows it.
        if flags & 0x0800:
            creation |= subprocess.CREATE_BREAKAWAY_FROM_JOB
        elif not flags & 0x1000:
            log("lifetime_restricted")
            return 1
    subprocess.Popen([sys.executable, "-IB", __file__, "--watch", str(pid)], cwd=ROOT,
                     creationflags=creation, close_fds=True, stdin=subprocess.DEVNULL,
                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    return 0


def stamp():
    return tuple((file.stat().st_mtime_ns, file.stat().st_size) for file in (APP, LAUNCHER))


def latest_run():
    db = sqlite3.connect(JOURNAL.as_uri() + "?mode=ro", uri=True, timeout=5)
    try:
        return db.execute("SELECT process_id, started_at, stopped_at, stop_reason, launch_context "
                          "FROM service_runs ORDER BY started_at DESC LIMIT 1").fetchone()
    finally:
        db.close()


def ready_pid():
    status = json.loads((DATA / "startup-status.json").read_text("utf-8-sig"))["lastSuccess"]
    if status["isolatedInstance"] is not True or status["outcome"] not in ("reused", "ready"):
        return None
    return int(status["serviceProcessId"])


def wait_for_service(pid, expected_image=None):
    # SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, no process modification rights.
    handle = kernel.OpenProcess(0x101000, False, pid)
    if not handle:
        raise c.WinError(c.get_last_error())
    try:
        name = c.create_unicode_buffer(32768)
        size = w.DWORD(len(name))
        if not kernel.QueryFullProcessImageNameW(handle, 0, name, c.byref(size)):
            raise c.WinError(c.get_last_error())
        if Path(name.value).resolve() != (expected_image or ROOT / "dotnet" / "dotnet.exe").resolve():
            raise ValueError("not this installation")
        log("watching", service=pid, killOnClose=False,
            guardInJob=belongs_to_job(os.getpid()), serviceInJob=belongs_to_job(pid))
        while True:
            result = kernel.WaitForSingleObject(handle, 15000)
            if result == 0:
                break
            if result != 258:
                raise c.WinError(c.get_last_error())
            if HOLD.exists():
                return None
        code = w.DWORD()
        if not kernel.GetExitCodeProcess(handle, c.byref(code)):
            raise c.WinError(c.get_last_error())
        return code.value
    finally:
        kernel.CloseHandle(handle)


def recover():
    shell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    env = os.environ.copy()
    for name in ("CLAUDE_CONFIG_DIR", "T3CODE_HOME", "CODEX_HOME", "TOKENSCOPE_ENDPOINT_FILE", "TOKENSCOPE_BROWSER_PATH"):
        env.pop(name, None)
    cmd = [str(shell), "-NoProfile", "-WindowStyle", "Hidden",
           "-File", str(LAUNCHER), "-Background", "-IsolatedInstance"]
    return subprocess.run(cmd, cwd=ROOT, env=env, creationflags=subprocess.CREATE_NO_WINDOW,
                          stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                          stderr=subprocess.DEVNULL).returncode


def supervise(pid):
    original = stamp()
    retries = deque()
    while not HOLD.exists():
        run = latest_run()
        if not run or run[0] != pid or run[4] != "isolated" or run[2] or ready_pid() != pid:
            log("ownership_changed")
            return
        code = wait_for_service(pid)
        if code is None or HOLD.exists():
            log("paused")
            return
        # StopRunAsync records user exit before releasing the worker. A launch or
        # update by someone else also ends our ownership, even if the PID is reused.
        after = latest_run()
        if after != run or stamp() != original:
            log("closed_or_replaced", service=pid, exitCode=code)
            return
        log("unexpected_exit", service=pid, exitCode=code)
        now = time.monotonic()
        while retries and now - retries[0] >= 900:
            retries.popleft()
        if len(retries) >= 3:
            log("restart_limit")
            return
        time.sleep((2, 8, 30)[len(retries)])
        waited = 0
        while is_shutting_down():
            if HOLD.exists() or latest_run() != run or stamp() != original:
                log("handoff")
                return
            if waited >= SHUTDOWN_WAIT_LIMIT:
                log("shutting_down", service=pid)
                return
            time.sleep(SHUTDOWN_POLL_SECONDS)
            waited += SHUTDOWN_POLL_SECONDS
        if HOLD.exists() or latest_run() != run or stamp() != original:
            log("handoff")
            return
        retries.append(now)
        result = recover()
        if result:
            log("launcher_failed", code=result)
            return
        pid = ready_pid()
        log("recovered", service=pid)


def main():
    if sys.argv[1] == "--lifetime":
        print("job" if belongs_to_job(int(sys.argv[2])) else "desktop")
        return 0
    if HOLD.exists():
        return 0
    pid = int(sys.argv[2])
    if sys.argv[1] == "--start":
        return spawn_guard(pid)
    if sys.argv[1] != "--watch" or job_flags() & 0x2000:
        log("unsafe_lifetime")
        return 1
    # At a shutdown Windows closes programs from a high level to a low one, and all begin at 0x280. Closed before the one that
    # blocks it, this process could not bring the service back once the user cancels.
    kernel.SetProcessShutdownParameters(0x100, 0)
    with (DATA / ".session-guard.lock").open("a+b") as lock:
        lock.seek(0)
        try:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError as e:
            if e.errno == 13:
                return 0
            raise
        supervise(pid)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as error:
        log("guard_error", kind=type(error).__name__)
        raise SystemExit(1)

