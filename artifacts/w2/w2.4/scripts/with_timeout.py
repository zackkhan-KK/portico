"""usage: with_timeout.py <seconds> <command...>
Runs the command in its own process group and, when it has not finished within <seconds>, kills the WHOLE group (a `dotnet test` leaves a testhost behind
if only its parent is killed), prints `PORTICO-STEP-TIMEOUT after <seconds>s: <command>` and exits 124. Otherwise exits with the command's own status.
A hung step is a failed step: the evidence scripts look for that line and mark the run INVALID."""
import os, signal, subprocess, sys

seconds = int(sys.argv[1])
cmd = sys.argv[2:]
p = subprocess.Popen(cmd, start_new_session=True)
try:
    sys.exit(p.wait(timeout=seconds))
except subprocess.TimeoutExpired:
    for sig in (signal.SIGTERM, signal.SIGKILL):
        try: os.killpg(p.pid, sig)
        except ProcessLookupError: break
        try: p.wait(timeout=10); break
        except subprocess.TimeoutExpired: pass
    print('PORTICO-STEP-TIMEOUT after %ds: %s' % (seconds, ' '.join(cmd)[:200]), flush=True)
    sys.exit(124)
