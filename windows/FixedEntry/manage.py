"""Read or stop a verified, idle upstream CATunnel fixed-entry helper on Linux."""
import contextlib
import ctypes
import errno
import fcntl
import hashlib
import json
import os
from pathlib import Path
import select
import signal
import socket
import stat
import sys


def load_installer():
    source = sys.stdin.buffer.read(65537)
    if hashlib.sha256(source).hexdigest() != "dc1046ddd5e80b152dbe421687999cd997dddf29c3d405409e1cafe97bb1a91e":
        raise ValueError("installer_mismatch")
    upstream = {"__name__": "catunnel_upstream_install"}
    exec(compile(source, "CATunnel upstream installer", "exec"), upstream)
    return upstream


def listener_state(upstream, runtime, port):
    fail = upstream["fail"]
    ready = upstream["read_json"](runtime / "ready.json")
    pid, epoch = ready.get("pid"), ready.get("epoch")
    if (type(pid) is not int or pid <= 0 or ready.get("port") != port
            or not isinstance(epoch, str) or not upstream["EPOCH"].fullmatch(epoch)):
        fail("helper_identity_mismatch")

    sock_path = runtime / "control.sock"
    info = sock_path.lstat()
    if (not stat.S_ISSOCK(info.st_mode) or info.st_uid != os.getuid()
            or stat.S_IMODE(info.st_mode) != 0o600 or info.st_nlink != 1):
        fail("file_unsafe")
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as control:
        control.settimeout(3)
        control.connect(str(sock_path))
        if upstream["peer_pid"](control) != pid:
            fail("helper_identity_mismatch")
        control.sendall(b'{"op":"status"}\n')
        with control.makefile("rb") as reader:
            line = reader.readline(upstream["LINE_LIMIT"] + 1)

    if not line.endswith(b"\n") or len(line) > upstream["LINE_LIMIT"]:
        fail("helper_identity_mismatch")
    state = json.loads(line)
    if (type(state) is not dict or state.get("ok") is not True or state.get("port") != port
            or state.get("epoch") != epoch or type(state.get("generation")) is not int
            or state["generation"] < 0 or "active_generation" not in state or "backend_port" not in state):
        fail("helper_identity_mismatch")
    active, backend = state["active_generation"], state["backend_port"]
    if (active is None) != (backend is None) or (active is not None and
            (type(active) is not int or not 1 <= active <= state["generation"]
             or type(backend) is not int or not 1 <= backend <= 65535)):
        fail("helper_identity_mismatch")
    return dict(pid=pid, epoch=epoch, generation=state["generation"], active_generation=active, backend_port=backend)


def pidfd_call(number, *values):
    # Linux 5.4 has these syscalls even when Python and libc predate their wrappers.
    if sys.platform != "linux" or os.uname().machine not in ("x86_64", "aarch64"):
        raise OSError(errno.ENOSYS, "pidfd unavailable")
    libc = ctypes.CDLL(None, use_errno=True)
    libc.syscall.restype = ctypes.c_long
    result = libc.syscall(ctypes.c_long(number), *(ctypes.c_long(value) for value in values))
    if result < 0:
        raise OSError(ctypes.get_errno(), "pidfd unavailable")
    return int(result)


def stop_verified(upstream, runtime, helper, port, expected_epoch):
    fail = upstream["fail"]
    if not upstream["EPOCH"].fullmatch(expected_epoch):
        fail("expected_epoch_required")
    before = listener_state(upstream, runtime, port)
    if before["epoch"] != expected_epoch:
        fail("helper_identity_mismatch")
    if before["active_generation"] is not None:
        fail("active_entry")

    pid = before["pid"]
    try:
        handle = os.pidfd_open(pid) if hasattr(os, "pidfd_open") else pidfd_call(434, pid, 0)
    except OSError:
        fail("stop_identity_unavailable")
    try:
        args_path = Path("/proc") / str(pid) / "cmdline"
        if args_path.stat().st_uid != os.getuid():
            fail("helper_identity_mismatch")
        with args_path.open("rb") as source:
            args = source.read(8193)
        expected_args = ["-I", str(helper), "serve", "--runtime-dir", str(runtime), "--port", str(port)]
        if len(args) > 8192 or args.split(b"\0")[1:] != [os.fsencode(item) for item in expected_args] + [b""]:
            fail("helper_identity_mismatch")
        # Check the authenticated control peer again after pinning the Linux process handle.
        current = listener_state(upstream, runtime, port)
        if current != before:
            fail("helper_identity_mismatch")
        try:
            if hasattr(signal, "pidfd_send_signal"):
                signal.pidfd_send_signal(handle, signal.SIGTERM)
            else:
                pidfd_call(424, handle, signal.SIGTERM, 0, 0)
        except OSError:
            fail("stop_identity_unavailable")
        waiting = select.poll()
        waiting.register(handle, select.POLLIN)
        if not waiting.poll(6000) or upstream["runtime_running"](runtime):
            fail("stop_unconfirmed")
    finally:
        os.close(handle)


def manage(upstream, action, port, digest, expected_epoch):
    fail = upstream["fail"]
    if sys.version_info < (3, 9) or sys.platform != "linux":
        fail("python_unsupported")
    if not 1 <= port <= 65535 or not upstream["HEX"].fullmatch(digest):
        fail("arguments_invalid")

    home = Path.home()
    home_info = home.lstat()
    if not stat.S_ISDIR(home_info.st_mode) or home_info.st_uid != os.getuid() or home_info.st_mode & 0o022:
        fail("home_unsafe")
    base = home / ".catunnel" / "fixed-entry"
    target = base / str(port)
    for path in (base.parent, base, target):
        if not os.path.lexists(path):
            if action == "stop":
                fail("runtime_missing")
            return dict(state="missing")
        upstream["directory"](path)

    helper, runtime = target / "relay.py", target / "r"
    with contextlib.ExitStack() as cleanups:
        if action == "stop":
            # Serialize against the upstream installer. No lock is created by status or stop.
            lock = upstream["open_file"](base / (str(port) + ".install.lock"), os.O_RDWR)
            cleanups.callback(os.close, lock)
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                fail("install_busy")
        upstream["names"](target, ("relay.py", "manifest.json", "r", "relay.log"))
        expected_manifest = dict(version=1, port=port, sha256=digest, helper="relay.py", runtime="r")
        if (upstream["read_json"](target / "manifest.json") != expected_manifest
                or hashlib.sha256(upstream["read_file"](helper, upstream["PAYLOAD_LIMIT"])).hexdigest() != digest):
            fail("installation_mismatch")
        if not upstream["runtime_running"](runtime):
            return dict(state="stopped")
        if action == "stop":
            stop_verified(upstream, runtime, helper, port, expected_epoch)
            return dict(state="stopped")
        return dict(state="running", **listener_state(upstream, runtime, port))


def main():
    os.umask(0o077)
    try:
        upstream = load_installer()
    except Exception:
        print('{"version":1,"ok":false,"error":"installer_mismatch"}')
        return 1
    try:
        parser = upstream["Arguments"](add_help=False)
        parser.add_argument("--action", choices=("status", "stop"), required=True)
        parser.add_argument("--port", type=int, required=True)
        parser.add_argument("--sha256", required=True)
        parser.add_argument("--expected-epoch", default="")
        args = parser.parse_args()
        result = dict(version=1, ok=True, port=args.port,
                      **manage(upstream, args.action, args.port, args.sha256, args.expected_epoch))
    except upstream["InstallError"] as failure:
        result = dict(version=1, ok=False, error=str(failure))
    except Exception:
        result = dict(version=1, ok=False, error="management_io_failed")
    print(json.dumps(result, separators=(",", ":")))
    return 0 if result["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
