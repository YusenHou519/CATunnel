#!/usr/bin/env python3
"""Start and supervise one previously installed CATunnel relay on its original Linux node."""
import argparse
import contextlib
import errno
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import signal
import socket
import stat
import struct
import subprocess
import sys
import tempfile
import threading
import time


RELAY_HASH = "6cb946cd2a95446c9c7bcfbb437ea86503be2451d7689b991cd52507c546ee75"
STOP = threading.Event()


class BootError(Exception):
    pass


def private_directory(path):
    info = path.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or stat.S_IMODE(info.st_mode) != 0o700:
        raise BootError("directory_not_private")


def private_file(path, flags=os.O_RDONLY):
    fd = os.open(path, flags | os.O_NOFOLLOW, 0o600)
    info = os.fstat(fd)
    if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid()
            or stat.S_IMODE(info.st_mode) != 0o600 or info.st_nlink != 1):
        os.close(fd)
        raise BootError("file_not_private")
    return fd


def read_file(path, limit=4096):
    with os.fdopen(private_file(path), "rb") as source:
        info = os.fstat(source.fileno())
        data = source.read(limit + 1)
    if len(data) > limit:
        raise BootError("file_too_large")
    return data, info.st_ino


def token(value):
    return isinstance(value, str) and re.fullmatch(r"[0-9a-f]{32}", value) is not None


def store_record(path, data):
    fd, filename = tempfile.mkstemp(prefix=f".{path.name}.", dir=path.parent)
    source = Path(filename)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as output:
            json.dump(data, output, separators=(",", ":"))
            output.flush()
            os.fsync(output.fileno())
        os.replace(source, path)
    finally:
        with contextlib.suppress(FileNotFoundError):
            source.unlink()


def owned_socket(path):
    info = path.lstat()
    if not stat.S_ISSOCK(info.st_mode) or info.st_uid != os.getuid() or stat.S_IMODE(info.st_mode) != 0o600:
        raise BootError("socket_not_private")
    return info.st_ino


def json_object(raw):
    value = json.loads(raw)
    if not isinstance(value, dict):
        raise BootError("invalid_record")
    return value


def acquire(fd):
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        return True
    except BlockingIOError:
        return False


class Installation:
    def __init__(self, port):
        self.port = port
        home = Path.home()
        self.boot = home / ".catunnel" / "fixed-entry-boot"
        base = home / ".catunnel" / "fixed-entry"
        self.target = base / str(port)
        self.runtime = self.target / "r"
        for directory in (base.parent, self.boot, base, self.target, self.runtime):
            private_directory(directory)
        self.relay = self.target / "relay.py"
        expected = {"version": 1, "port": port, "sha256": RELAY_HASH, "helper": "relay.py", "runtime": "r"}
        if json_object(read_file(self.target / "manifest.json")[0]) != expected:
            raise BootError("installation_manifest_mismatch")
        if hashlib.sha256(read_file(self.relay, 262144)[0]).hexdigest() != RELAY_HASH:
            raise BootError("installation_hash_mismatch")
        self.guard = self.boot / f"{port}.lock"
        self.record = self.boot / f"{port}.json"
        self.install_lock = base / f"{port}.install.lock"
        self.socket = self.runtime / "control.sock"
        self.ready = self.runtime / "ready.json"
        self.node = socket.gethostname()
        self.machine = Path("/etc/machine-id").read_text(encoding="ascii").strip()
        if not token(self.machine):
            raise BootError("machine_identity_unavailable")

    def saved_record(self):
        data = json_object(read_file(self.record)[0])
        if (data.get("port"), data.get("node"), data.get("machine")) != (self.port, self.node, self.machine):
            raise BootError("wrong_node")
        return data

    def current_record(self):
        raw, ready_inode = read_file(self.ready)
        ready = json_object(raw)
        pid, epoch = ready.get("pid"), ready.get("epoch")
        if ready.get("port") != self.port or type(pid) is not int or pid <= 0 or not token(epoch):
            raise BootError("ready_invalid")
        socket_inode = owned_socket(self.socket)
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as channel:
            channel.settimeout(2)
            channel.connect(str(self.socket))
            peer, uid, _ = struct.unpack("3i", channel.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
            if (peer, uid) != (pid, os.getuid()):
                raise BootError("relay_identity_mismatch")
            channel.sendall(b'{"op":"status"}\n')
            with channel.makefile("rb") as reader:
                reply = reader.readline(4097)
                if len(reply) > 4096 or not reply.endswith(b"\n"):
                    raise BootError("unexpected_control_reply")
                status = json_object(reply)
        if not status.get("ok") or (status.get("epoch"), status.get("port")) != (epoch, self.port):
            raise BootError("relay_identity_mismatch")
        command = Path(f"/proc/{pid}/cmdline").read_bytes().rstrip(b"\0").split(b"\0")
        expected = list(map(os.fsencode, [str(self.relay), "serve", "--runtime-dir", str(self.runtime), "--port", str(self.port)]))
        if not any(command[index:index + len(expected)] == expected for index in range(1, len(command))):
            raise BootError("relay_command_mismatch")
        return dict(port=self.port, node=self.node, machine=self.machine, pid=pid, epoch=epoch,
                    ready_inode=ready_inode, socket_inode=socket_inode)

    def clear_stale_under_lock(self, data):
        names = {path.name for path in self.runtime.iterdir()}
        if not names <= {"relay.lock", "ready.json", "control.sock"}:
            raise BootError("runtime_has_unknown_paths")
        if "ready.json" in names:
            raw, inode = read_file(self.ready)
            ready = json_object(raw)
            if (inode, ready.get("port"), ready.get("pid"), ready.get("epoch")) != (
                    data.get("ready_inode"), self.port, data.get("pid"), data.get("epoch")):
                raise BootError("stale_ready_not_recognized")
        if "control.sock" in names:
            if owned_socket(self.socket) != data.get("socket_inode"):
                raise BootError("stale_socket_not_recognized")
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as check:
                check.settimeout(1)
                try:
                    check.connect(str(self.socket))
                except OSError as error:
                    if error.errno not in (errno.ECONNREFUSED, errno.ENOENT):
                        raise BootError("socket_status_unconfirmed") from None
                else:
                    raise BootError("socket_still_serving")
        for name in ("ready.json", "control.sock"):
            if name in names:
                (self.runtime / name).unlink()

    def prepare(self):
        if self.record.exists():
            self.saved_record()
        data = self.current_record()
        store_record(self.record, data)
        print(f"prepared {self.node} 127.0.0.1:{self.port}", flush=True)

    def run(self):
        self.saved_record()
        while not STOP.is_set():
            child = None
            with os.fdopen(private_file(self.install_lock, os.O_RDWR | os.O_CREAT), "rb") as setup:
                if not acquire(setup.fileno()):
                    STOP.wait(2)
                    continue
                with os.fdopen(private_file(self.runtime / "relay.lock", os.O_RDWR | os.O_CREAT), "rb") as runtime:
                    if acquire(runtime.fileno()):
                        self.clear_stale_under_lock(self.saved_record())
                        start = True
                    else:
                        start = False
                if not start:
                    try:
                        data = self.current_record()
                    except (OSError, ValueError, BootError):
                        data = None  # The owner may not have finished starting.
                    if data is not None and data != self.saved_record():
                        store_record(self.record, data)
                if start and not STOP.is_set():
                    child = subprocess.Popen([sys.executable, "-I", str(self.relay), "serve", "--runtime-dir",
                                              str(self.runtime), "--port", str(self.port)], stdin=subprocess.DEVNULL)
                    try:
                        deadline = time.monotonic() + 8
                        while child.poll() is None and not STOP.is_set() and time.monotonic() < deadline:
                            try:
                                data = self.current_record()
                                if data["pid"] != child.pid:
                                    raise BootError("started_child_identity_mismatch")
                            except (OSError, ValueError, BootError):
                                STOP.wait(0.25)
                                continue
                            store_record(self.record, data)
                            print(f"started {self.node} 127.0.0.1:{self.port}", flush=True)
                            break
                        else:
                            stop_child(child)
                            child = None
                    except BaseException:
                        stop_child(child)
                        raise
            if child is not None:
                try:
                    while child.poll() is None and not STOP.wait(2):
                        pass
                finally:
                    stop_child(child)
            STOP.wait(4)


def stop_child(child):
    if child.poll() is None:
        try:
            child.terminate()
            child.wait(timeout=5)
        except ProcessLookupError:
            pass
        except subprocess.TimeoutExpired:
            child.kill()
            child.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("prepare", "run"))
    parser.add_argument("--port", type=int, required=True)
    args = parser.parse_args()
    if not 1024 <= args.port <= 65535:
        parser.error("port out of range")
    for signum in (signal.SIGTERM, signal.SIGINT):
        signal.signal(signum, lambda *_: STOP.set())
    try:
        entry = Installation(args.port)
        with os.fdopen(private_file(entry.guard, os.O_RDWR | os.O_CREAT), "rb") as guard:
            if acquire(guard.fileno()):
                (entry.prepare if args.action == "prepare" else entry.run)()
            elif args.action == "prepare":
                raise BootError("already_managed")
    except (OSError, ValueError, BootError) as error:
        code = str(error) if isinstance(error, BootError) else "startup_unconfirmed"
        print(f"CATunnel boot relay: {code}", file=sys.stderr, flush=True)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
