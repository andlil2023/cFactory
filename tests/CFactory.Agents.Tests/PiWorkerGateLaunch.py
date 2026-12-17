"""Linux only: keep orphan ownership local to one invocation, not the test host."""
import ctypes
import os
import select
import signal
import sys
import time
from pathlib import Path


def supervise():
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.prctl(36, 1, 0, 0, 0) != 0:  # PR_SET_CHILD_SUBREAPER
        raise OSError(ctypes.get_errno(), 'cannot establish Linux child subreaper')
    children = Path(f'/proc/self/task/{os.getpid()}/children')
    children.read_text()  # require Linux procfs before launching anything
    if os.read(0, 1) != b'1':
        return 125
    with open(os.devnull, 'rb') as null:
        root = os.posix_spawnp(sys.argv[2], sys.argv[2:], os.environ,
                               file_actions=[(os.POSIX_SPAWN_DUP2, null.fileno(), 0)])
    status = 125
    stopping = False
    while True:
        try:
            pid, code = os.waitpid(-1, os.WNOHANG)
        except ChildProcessError:
            return status  # no children left, including adopted detached descendants
        if pid:
            if pid == root:
                status = os.waitstatus_to_exitcode(code)
            continue
        if not stopping:
            # The .NET host closes the control pipe at timeout or on exit.
            stopping = bool(select.select([0], [], [], 0.02)[0])
        if stopping:
            # Only direct children, never unrelated processes. No PID reuse until
            # we reap them. Repeat as deeper descendants are reparented to us.
            for child in children.read_text().split():
                try:
                    os.kill(int(child), signal.SIGKILL)
                except ProcessLookupError:
                    pass
            time.sleep(0.01)


try:
    sys.exit(supervise())
except OSError as error:
    Path(sys.argv[1]).write_text(str(error))
    sys.exit(125)
