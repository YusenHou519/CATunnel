#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Prepare', 'Enable', 'Status', 'Disable')][string]$Action,
    [Parameter(Mandatory)][ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z')][string]$SshAlias,
    [Parameter(Mandatory)][ValidateRange(1024, 65535)][int]$RemotePort,
    [ValidatePattern('\A(?:python3|/[A-Za-z0-9_./-]+)\z')][string]$PythonPath = 'python3',
    [ValidateSet('Reboot', 'TestMinute')][string]$Schedule = 'Reboot',
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z')][string]$ProxyJump
)

$ErrorActionPreference = 'Stop'
if ($Schedule -eq 'TestMinute' -and $RemotePort -notin @(27891, 27893, 27894)) {
    throw 'A recurring test schedule may only use one of the designated test ports.'
}

$bootSource = Join-Path $PSScriptRoot 'boot_relay.py'
[byte[]]$boot = [IO.File]::ReadAllBytes($bootSource)
if ($boot.Length -eq 0 -or $boot.Length -gt 131072) { throw 'The boot launcher has an invalid size.' }
$digest = (Get-FileHash -LiteralPath $bootSource -Algorithm SHA256).Hash.ToLowerInvariant()

# Run the account-scoped crontab editor through stdin. No program or path values are injected into a shell.
$source = @'
import fcntl
import hashlib
import json
import os
from pathlib import Path
import runpy
import secrets
import shlex
import shutil
import stat
import subprocess
import sys


def guard(condition, code):
    if not condition:
        raise ValueError(code)


def owned_dir(path, create=False):
    if create:
        path.mkdir(mode=0o700, exist_ok=True)
    info = path.lstat()
    guard(stat.S_ISDIR(info.st_mode) and info.st_uid == os.getuid()
          and stat.S_IMODE(info.st_mode) == 0o700, "directory_unsafe")


def owned_file(path):
    info = path.lstat()
    guard(stat.S_ISREG(info.st_mode) and info.st_uid == os.getuid() and info.st_nlink == 1
          and stat.S_IMODE(info.st_mode) == 0o600, "file_unsafe")
    return info


def upload(path, body, digest):
    if os.path.lexists(path):
        verify(path, digest)
        return
    guard(hashlib.sha256(body).hexdigest() == digest, "launcher_upload_mismatch")
    temp = path.with_name(".upload-" + secrets.token_hex(12))
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW
    try:
        with os.fdopen(os.open(temp, flags, 0o600), "wb") as target:
            target.write(body)
            target.flush()
            os.fsync(target.fileno())
        os.link(temp, path, follow_symlinks=False)
    finally:
        temp.unlink(missing_ok=True)
    verify(path, digest)


def verify(path, digest):
    with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as source:
        info = os.fstat(source.fileno())
        guard(stat.S_ISREG(info.st_mode) and info.st_uid == os.getuid() and info.st_nlink == 1
              and stat.S_IMODE(info.st_mode) == 0o600 and info.st_size <= 131072, "launcher_unsafe")
        guard(hashlib.sha256(source.read(131073)).hexdigest() == digest, "launcher_conflict")


def verify_scope(launcher, port):
    code = runpy.run_path(str(launcher), run_name="catunnel_boot_configuration")
    try:
        code["Installation"](port).saved_record()
    except code["BootError"] as failure:
        guard(False, str(failure))


def cron_read(crontab):
    result = subprocess.run([crontab, "-l"], capture_output=True, env={**os.environ, "LC_ALL": "C"}, timeout=8)
    if result.returncode == 1 and not result.stdout and result.stderr.startswith(b"no crontab for "):
        return b""
    guard(result.returncode == 0 and len(result.stdout) <= 131072, "crontab_read_failed")
    return result.stdout


def cron_write(crontab, prior, contents):
    guard(prior == cron_read(crontab), "crontab_changed_concurrently")
    result = subprocess.run([crontab, "-"], input=contents, capture_output=True, timeout=8)
    guard(result.returncode == 0, "crontab_write_failed")
    guard(cron_read(crontab) == contents, "crontab_confirmation_failed")


def main():
    action, port_text, schedule, digest = sys.argv[1:]
    port = int(port_text)
    guard(sys.platform == "linux" and sys.version_info >= (3, 9), "linux_python_required")
    guard(1024 <= port <= 65535, "port_invalid")
    guard(schedule in ("reboot", "testminute"), "schedule_invalid")
    guard(schedule != "testminute" or port in (27891, 27893, 27894), "test_port_required")
    home = Path.home()
    info = home.lstat()
    guard(home.is_absolute() and stat.S_ISDIR(info.st_mode) and info.st_uid == os.getuid()
          and info.st_mode & 0o022 == 0 and not any(c in str(home) for c in "\n\r\0%"), "home_unsafe")
    base = home / ".catunnel" / "fixed-entry-boot"
    launcher = base / "boot_relay.py"
    log = base / f"cron-{port}.log"
    interpreter = Path(sys.executable)
    guard(interpreter.is_absolute() and not any(c in str(interpreter) for c in "\n\r\0%"), "python_unsafe")

    crontab = shutil.which("crontab")
    guard(crontab is not None, "crontab_unavailable")
    marker = f" # CATUNNEL-FIXED-ENTRY-BOOT:{port}"
    target_args = shlex.join([str(interpreter), "-I", str(launcher), "run", "--port", str(port)])
    command = f" umask 077; exec {target_args} >>{shlex.quote(str(log))} 2>&1{marker}\n"
    expected = {"reboot": ("@reboot" + command).encode(), "testminute": ("* * * * *" + command).encode()}
    marker = marker.encode()

    if action == "prepare":
        owned_dir(base.parent)
        owned_dir(base, create=True)
        upload(launcher, sys.stdin.buffer.read(131073), digest)
        launched = subprocess.run([str(interpreter), "-I", str(launcher), "prepare", "--port", str(port)],
                                  stdin=subprocess.DEVNULL, capture_output=True, timeout=30)
        if launched.returncode != 0:
            try:
                detail = json.loads(launched.stdout).get("error", "")
            except (ValueError, AttributeError):
                detail = ""
            if not isinstance(detail, str) or not detail.isascii() or not detail.replace("_", "").isalnum():
                detail = "unconfirmed"
            guard(False, "boot_prepare_failed_" + detail[:45])
        return dict(action=action, port=port, launcher_verified=True)

    if action == "status":
        exists = os.path.lexists(launcher)
        prepared = exists and os.path.lexists(base / f"{port}.json")
        if exists:
            owned_dir(base.parent)
            owned_dir(base)
            verify(launcher, digest)
            if prepared:
                verify_scope(launcher, port)
        entries = [line for line in cron_read(crontab).splitlines(keepends=True) if line.rstrip(b"\r\n").endswith(marker)]
        guard(len(entries) <= 1 and all(line in expected.values() for line in entries), "cron_entry_conflict")
        guard(not entries or prepared, "prepared_record_required")
        configured = next((name for name, line in expected.items() if entries == [line]), None)
        return dict(action=action, port=port, schedule=configured, launcher_verified=exists)

    guard(action in ("enable", "disable"), "action_invalid")
    owned_dir(base.parent)
    owned_dir(base)
    verify(launcher, digest)
    verify_scope(launcher, port)
    flags = os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW | os.O_NONBLOCK
    lock_path = base / "cron-config.lock"
    with os.fdopen(os.open(lock_path, flags, 0o600), "rb+") as lock:
        lock_info = os.fstat(lock.fileno())
        guard(stat.S_ISREG(lock_info.st_mode) and lock_info.st_uid == os.getuid() and lock_info.st_nlink == 1
              and stat.S_IMODE(lock_info.st_mode) == 0o600, "cron_lock_unsafe")
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        prior = cron_read(crontab)
        entries = prior.splitlines(keepends=True)
        owned = [line for line in entries if line.rstrip(b"\r\n").endswith(marker)]
        guard(len(owned) <= 1 and all(line in expected.values() for line in owned), "cron_entry_conflict")
        rest = b"".join(line for line in entries if line not in owned)
        target = expected[schedule] if action == "enable" else b""
        if action == "enable":
            with os.fdopen(os.open(log, os.O_WRONLY | os.O_APPEND | os.O_CREAT | os.O_NOFOLLOW | os.O_NONBLOCK, 0o600), "ab"):
                owned_file(log)
        contents = rest + (b"\n" if target and rest and not rest.endswith(b"\n") else b"") + target
        if contents != prior:
            cron_write(crontab, prior, contents)
        return dict(action=action, port=port, schedule=schedule if target else None, launcher_verified=True)


os.umask(0o077)
try:
    response = dict(ok=True, **main())
except (ValueError, BlockingIOError) as failure:
    code = str(failure)
    response = dict(ok=False, error=code if code.isascii() and code.replace("_", "").isalnum() else "configuration_failed")
except Exception:
    response = dict(ok=False, error="configuration_failed")
print(json.dumps(response, separators=(",", ":")))
sys.exit(0 if response["ok"] else 1)
'@

function Format-WindowsArgument([string]$Value) {
    $escaped = $Value -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return ('"' + $escaped + '"')
}

$ssh = Join-Path $env:WINDIR 'System32\OpenSSH\ssh.exe'
$bootstrap = 'import sys; n=int(sys.stdin.buffer.readline(9)); assert 0<n<=65536; src=sys.stdin.buffer.read(n); assert len(src)==n; exec(compile(src,"CATunnel boot configuration","exec"))'
$port = $RemotePort.ToString([Globalization.CultureInfo]::InvariantCulture)
$command = "'$PythonPath' -I -c '$bootstrap' $($Action.ToLowerInvariant()) $port $($Schedule.ToLowerInvariant()) $digest"
$argv = @('-T','-a','-x','-o','BatchMode=yes','-o','ConnectTimeout=8','-o','StrictHostKeyChecking=yes',
    '-o','UpdateHostKeys=no','-o','ClearAllForwardings=yes','-o','ControlMaster=no','-o','ControlPath=none',
    '-o','PermitLocalCommand=no','-o','RemoteCommand=none','-o','SessionType=default')
if ($ProxyJump) {
    $jumpExe = $ssh.Replace('\', '/')
    if ($jumpExe -notmatch '\A[A-Za-z]:/[A-Za-z0-9._/-]+\z') { throw 'Unsupported proxy SSH executable path.' }
    $jump = "$jumpExe -T -a -x -o BatchMode=yes -o StrictHostKeyChecking=yes -o UpdateHostKeys=no -o ClearAllForwardings=yes -o ControlMaster=no -o ControlPath=none -o PermitLocalCommand=no -o ConnectTimeout=8 -W %h:%p -- $ProxyJump"
    $argv += @('-o', "ProxyCommand=$jump")
}
$argv += @('--',$SshAlias,$command)
$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = $ssh
$start.Arguments = ($argv | ForEach-Object { Format-WindowsArgument $_ }) -join ' '
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
if ($start.PSObject.Properties['StandardInputEncoding']) {
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
}

$program = [Text.UTF8Encoding]::new($false).GetBytes($source)
$header = [Text.Encoding]::ASCII.GetBytes($program.Length.ToString([Globalization.CultureInfo]::InvariantCulture) + "`n")
[byte[]]$message = if ($Action -eq 'Prepare') { $header + $program + $boot } else { $header + $program }
$process = New-Object Diagnostics.Process
$process.StartInfo = $start
$started = $false
try {
    $started = $process.Start()
    if (!$started) { throw 'Could not start Windows OpenSSH.' }
    $out = $process.StandardOutput.ReadToEndAsync()
    $err = $process.StandardError.ReadToEndAsync()
    if (!$process.StandardInput.BaseStream.WriteAsync($message, 0, $message.Length).Wait(12000)) {
        throw 'Boot configuration upload timed out.'
    }
    $process.StandardInput.Close()
    if (!$process.WaitForExit(45000) -or !$out.Wait(3000) -or !$err.Wait(3000)) {
        throw 'Boot configuration timed out. Query Status before making another change.'
    }
    $line = $out.Result.Trim()
    if (!$line -or $line.Length -gt 8192 -or $line -match '[\r\n]') { throw 'No valid boot configuration response.' }
    $result = $line | ConvertFrom-Json
    if (!$result.ok -or $process.ExitCode -ne 0 -or $result.port -ne $RemotePort) {
        $code = if ($result.error -is [string] -and $result.error -match '\A[a-z0-9_]{1,80}\z') { $result.error } else { 'request_unconfirmed' }
        throw ('Boot configuration failed: ' + $code)
    }
    $result
}
finally {
    if ($started -and !$process.HasExited) {
        $process.Kill()
        [void]$process.WaitForExit(3000)
    }
    $process.Dispose()
}
