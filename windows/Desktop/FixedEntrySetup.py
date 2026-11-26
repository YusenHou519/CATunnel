"""Install and verify the pinned relay, or inspect it without modifying server state."""

import io
import ipaddress
import json
import os
import signal
import subprocess
import sys
from pathlib import Path


def read_asset(limit):
    size = int(sys.stdin.buffer.readline(9))
    if not 0 < size <= limit:
        raise ValueError("invalid asset length")
    source = sys.stdin.buffer.read(size)
    if len(source) != size:
        raise ValueError("truncated asset")
    return source


def find_listener(port):
    try:
        listing = subprocess.run(
            ["ss", "-H", "-ltn", "sport = :" + str(port)],
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=True, timeout=3,
            env=dict(os.environ, LC_ALL="C"),
        ).stdout
    except (OSError, subprocess.SubprocessError):
        return "unverified"
    if len(listing) > 8192:
        return "unverified"
    found = False
    for row in listing.decode("ascii", "replace").splitlines():
        columns = row.split()
        if len(columns) < 4 or columns[0] != "LISTEN":
            return "unverified"
        host, separator, service = columns[3].rpartition(":")
        if separator != ":" or service != str(port):
            return "unverified"
        host = host.strip("[]")
        if host == "*":
            return "external"
        try:
            address = ipaddress.ip_address(host)
        except ValueError:
            return "unverified"
        if not address.is_loopback:
            return "external"
        found |= address == ipaddress.IPv4Address("127.0.0.1")
    return "loopback" if found else "unverified" if listing else "missing"


def run():
    if sys.platform != "linux" or sys.version_info < (3, 9):
        return dict(ok=False, error="python_unsupported")
    action, port_text, digest = sys.argv[1:]
    port = int(port_text)
    manager = {"__name__": "catunnel_manager"}
    exec(compile(read_asset(65536), "CATunnel manager", "exec"), manager)
    installer = read_asset(65536)
    payload = read_asset(262144) if action == "install" else None
    # Use the upstream manager's pinned installer loader without leaving temporary files.
    original_input = sys.stdin
    try:
        sys.stdin = io.TextIOWrapper(io.BytesIO(installer))
        upstream = manager["load_installer"]()
    finally:
        sys.stdin = original_input

    def status():
        return manager["manage"](upstream, "status", port, digest, "")

    os.umask(0o077)
    try:
        result = status()
        if payload is not None:
            for signum in (signal.SIGHUP, signal.SIGINT, signal.SIGTERM):
                signal.signal(signum, upstream["interrupted"])
            if result.get("active_generation") is not None:
                return dict(ok=False, error="active_entry")
            before = find_listener(port)
            if before == "external":
                return dict(ok=False, error="entry_external")
            if before == "unverified":
                return dict(ok=False, error="listener_unverified")
            installed = upstream["install"](port, digest, payload)
            result = status()
            expected_target = Path.home() / ".catunnel" / "fixed-entry" / port_text
            if (installed["port"] != port or installed["sha256"] != digest
                    or Path(installed["helper_path"]) != expected_target / "relay.py"
                    or Path(installed["runtime_path"]) != expected_target / "r"
                    or result.get("state") != "running" or result.get("pid") != installed["pid"]):
                return dict(ok=False, error="installation_unverified")
            if result.get("active_generation") is not None:
                return dict(ok=False, error="active_entry")
            result["reused"] = installed["reused"]
    except upstream["InstallError"] as error:
        return dict(ok=False, error=str(error), entry=find_listener(port))

    backend = result.get("backend_port")
    return dict(ok=True, port=port, state=result["state"], entry=find_listener(port),
                reused=result.get("reused"), backend_port=backend,
                backend=find_listener(backend) if backend is not None else None)


if __name__ == "__main__":
    try:
        reply = run()
    except Exception:
        reply = dict(ok=False, error="request_unconfirmed")
    print("CATUNNEL_FIXED_SETUP_V1 " + json.dumps(reply, separators=(",", ":")), flush=True)
    sys.exit(0 if reply["ok"] else 1)
