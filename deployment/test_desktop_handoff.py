"""Controlled Windows release test: two disposable installations, no real ledger or T3 shutdown.
Run as the signed-in desktop user on Windows with python -IB test_desktop_handoff.py.
"""
import ctypes as c
from ctypes import wintypes as w
import json
import os
from pathlib import Path
import subprocess
import sys
import time

DEPLOY = Path(__file__).resolve().parent
sys.path.insert(0, str(DEPLOY))
from test_session_guard import installation

kernel = c.WinDLL("kernel32", use_last_error=True)
kernel.CreateJobObjectW.restype = w.HANDLE
kernel.AssignProcessToJobObject.argtypes = [w.HANDLE, w.HANDLE]
kernel.TerminateJobObject.argtypes = [w.HANDLE, w.UINT]
kernel.IsProcessInJob.argtypes = [w.HANDLE, w.HANDLE, c.POINTER(w.BOOL)]
kernel.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]
kernel.OpenProcess.restype = w.HANDLE
kernel.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
kernel.CloseHandle.argtypes = [w.HANDLE]


def checked(value):
    if not value:
        raise c.WinError(c.get_last_error())
    return value


def wait(cond, timeout=18):
    until = time.monotonic() + timeout
    while not cond():
        if time.monotonic() >= until:
            raise TimeoutError("test did not reach the expected state")
        time.sleep(.1)


def member(handle, group):
    yes = w.BOOL()
    checked(kernel.IsProcessInJob(handle, group, c.byref(yes)))
    return bool(yes.value)


# Start the real launcher preflight, with fixtures replacing only the service,
# receipt, and its HTTP check. The launcher and the guard execute unchanged.
STUB = r"""
param([switch]$Background,[switch]$IsolatedInstance,[Guid]$DesktopRequest=[Guid]::Empty)
$ErrorActionPreference='Stop'
$guard=Join-Path $PSScriptRoot 'TokenScope-SessionGuard.py'
$statusPath=Join-Path $PSScriptRoot 'data/startup-status.json'
function Get-ReadyTokenScopeEndpoint { return (Test-Path $statusPath) }
"""
RUN = r"""
if (!$Background -or !$IsolatedInstance) {throw 'wrong invocation'}
if ($DesktopRequest -eq [Guid]::Empty) {
    $start=[Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path "assigned")) {
        if($start.Elapsed.TotalSeconds -gt 10){throw 'test isolation failed'}
        Start-Sleep -Milliseconds 40
    }
}
if (!(Test-Path 'legacy') -and (Invoke-DesktopLaunch $guard)) { exit 0 }
$python=(Get-Command python.exe -CommandType Application|Select-Object -First 1).Source
& $python -IB held.py $DesktopRequest.ToString('N')
"""
HELD = """
import json,os,time,subprocess,sys,sqlite3
from pathlib import Path
pid=os.getpid()
with sqlite3.connect('data/runtime-journal.db')as db:
    db.execute('create table service_runs(process_id,started_at,stopped_at,stop_reason,launch_context)')
    db.execute("insert into service_runs values(?,?,null,null,'isolated')",(pid,time.time()))
receipt=dict(attemptId=sys.argv[1],isolatedInstance=True,outcome='ready',serviceProcessId=pid)
Path('data/receipt.tmp').write_text(json.dumps(dict(lastSuccess=receipt,recent=[receipt])))
Path('data/receipt.tmp').replace('data/startup-status.json')
subprocess.run([sys.executable,'-IB','guard_harness.py','--start',str(pid)],check=True)
deadline=time.monotonic()+40
while time.monotonic()<deadline and not Path('finish').exists():time.sleep(.1)
with db:db.execute("update service_runs set stopped_at=1,stop_reason='exit' where process_id=?",(pid,))
db.close()
"""


def exercise(legacy):
    with installation() as fixture:
        path=fixture.root
        src=(DEPLOY/'Start-TokenScope.ps1').read_text('utf-8-sig')
        start=src.index('function Invoke-DesktopLaunch(')
        end=src.index("\n$guard = Join-Path $PSScriptRoot",start)
        (path/'boot.ps1').write_text(STUB+src[start:end]+RUN,encoding="utf-8-sig")
        (path/'held.py').write_text(HELD,encoding="utf-8")
        if legacy:(path/'legacy').touch()
        job=checked(kernel.CreateJobObjectW(None,None))  # private job, flags = 0
        handles=[]
        try:
            ps=Path(os.environ["SystemRoot"])/'System32/WindowsPowerShell/v1.0/powershell.exe'
            owner=subprocess.Popen([str(ps),'-NoProfile','-WindowStyle','Hidden','-File',str(path/'boot.ps1'),
                                    '-Background','-IsolatedInstance'],cwd=path,creationflags=subprocess.CREATE_NO_WINDOW)
            checked(kernel.AssignProcessToJobObject(job, w.HANDLE(int(owner._handle))))
            (path/'assigned').touch()
            wait(lambda: fixture.log.exists() and 'watching' in fixture.log.read_text())
            row=fixture.events()[0]
            for which in ('service','guard'):
                handles.append(checked(kernel.OpenProcess(0x101000, False, row[which])))
            membership=[member(h,job)for h in handles]
            in_any_job=[member(h,None)for h in handles]
            if not legacy:
                assert owner.wait(timeout=8)==0
                assert not any(in_any_job)
            assert membership==[legacy,legacy]
            # Only this test's newly created job is terminated. No external PID is targeted.
            checked(kernel.TerminateJobObject(job,1))
            owner.wait(timeout=4)
            survived=[kernel.WaitForSingleObject(h,1200)==258 for h in handles]
            assert survived==[not legacy,not legacy]
            (path/'finish').touch()
            for h in handles:assert kernel.WaitForSingleObject(h,5000)==0
            if not legacy:assert [e["event"] for e in fixture.events()]==['watching','closed_or_replaced']
            return dict(inTestJob=membership,inAnyJob=in_any_job,aliveAfterRelease=survived)
        finally:
            (path/'finish').touch(exist_ok=True)
            for h in handles:kernel.CloseHandle(h)
            kernel.CloseHandle(job)


if __name__=='__main__':
    if not __debug__:raise SystemExit("requires assertions")
    print(json.dumps({"order":["service","guard"], "previous":exercise(True),"desktop":exercise(False)}))

