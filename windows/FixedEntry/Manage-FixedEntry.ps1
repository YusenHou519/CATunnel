#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Install', 'Status', 'Stop')][string]$Action,
    [Parameter(Mandatory)][ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z')][string]$SshAlias,
    [Parameter(Mandatory)][ValidateRange(1024, 65535)][int]$RemotePort,
    [ValidatePattern('\A(?:python3|/[A-Za-z0-9_./-]+)\z')][string]$PythonPath = 'python3',
    [ValidatePattern('\A[0-9a-f]{32}\z')][string]$ExpectedEpoch,
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z')][string]$ProxyJump
)

$ErrorActionPreference = 'Stop'
if ($Action -eq 'Stop' -and !$ExpectedEpoch) { throw 'Stop requires the epoch from a successful Status call.' }

$ssh = Join-Path $env:WINDIR 'System32\OpenSSH\ssh.exe'
$relay = Join-Path $PSScriptRoot 'relay.py'
$installer = Join-Path $PSScriptRoot 'install.py'
$manager = Join-Path $PSScriptRoot 'manage.py'
$relayHash = '6cb946cd2a95446c9c7bcfbb437ea86503be2451d7689b991cd52507c546ee75'
$installerHash = 'dc1046ddd5e80b152dbe421687999cd997dddf29c3d405409e1cafe97bb1a91e'

if ((Get-FileHash -LiteralPath $relay -Algorithm SHA256).Hash -ine $relayHash -or
    (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ine $installerHash) {
    throw 'Fixed-entry upstream assets do not match the pinned release.'
}

function Format-WindowsArgument([string]$Value) {
    $escaped = $Value -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return ('"' + $escaped + '"')
}

function Invoke-FixedEntryPython([string]$Source, [string]$InputPath, [string[]]$Arguments) {
    # A fixed, shell-quoted bootstrap reads the program and payload as exact bytes.
    $bootstrap = 'import sys; size=int(sys.stdin.buffer.readline(9)); assert 0<size<=65536; source=sys.stdin.buffer.read(size); assert len(source)==size; exec(compile(source,"CATunnel bootstrap","exec"))'
    $command = "'$PythonPath' -I -c '$bootstrap' " + ($Arguments -join ' ')
    $processArguments = @(
        '-T', '-a', '-x', '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=8',
        '-o', 'StrictHostKeyChecking=yes', '-o', 'UpdateHostKeys=no', '-o', 'ClearAllForwardings=yes',
        '-o', 'ControlMaster=no', '-o', 'ControlPath=none', '-o', 'PermitLocalCommand=no',
        '-o', 'RemoteCommand=none', '-o', 'SessionType=default'
    )
    if ($ProxyJump) {
        $jumpExe = $ssh.Replace('\', '/')
        if ($jumpExe -notmatch '\A[A-Za-z]:/[A-Za-z0-9._/-]+\z') { throw 'Unsupported proxy SSH executable path.' }
        $jump = "$jumpExe -T -a -x -o BatchMode=yes -o StrictHostKeyChecking=yes -o UpdateHostKeys=no -o ClearAllForwardings=yes -o ControlMaster=no -o ControlPath=none -o PermitLocalCommand=no -o ConnectTimeout=8 -W %h:%p -- $ProxyJump"
        $processArguments += @('-o', "ProxyCommand=$jump")
    }
    $processArguments += @('--', $SshAlias, $command)
    $code = [IO.File]::ReadAllBytes($Source)
    $inputBytes = [IO.File]::ReadAllBytes($InputPath)
    if (!$code.Length -or $code.Length -gt 65536 -or $inputBytes.Length -gt 262144) {
        throw 'Fixed-entry installation assets exceed the supported size.'
    }
    $header = [Text.Encoding]::ASCII.GetBytes(($code.Length.ToString([Globalization.CultureInfo]::InvariantCulture) + "`n"))
    [byte[]]$wire = $header + $code + $inputBytes
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $ssh
    $start.Arguments = ($processArguments | ForEach-Object { Format-WindowsArgument $_ }) -join ' '
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    if ($start.PSObject.Properties['StandardInputEncoding']) {
        $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    }

    $process = New-Object Diagnostics.Process
    $process.StartInfo = $start
    $started = $false
    try {
        $started = $process.Start()
        if (!$started) { throw 'Could not start Windows OpenSSH.' }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $writing = $process.StandardInput.BaseStream.WriteAsync($wire, 0, $wire.Length)
        if (!$writing.Wait(12000)) { throw 'SSH standard input timed out. Remote state is unconfirmed.' }
        $process.StandardInput.Close()
        $remaining = [Math]::Max(1, 45000 - [int]$timer.ElapsedMilliseconds)
        if (!$process.WaitForExit($remaining) -or !$output.Wait(3000) -or !$errors.Wait(3000)) {
            throw 'SSH fixed-entry request timed out. Remote state is unconfirmed.'
        }
        $line = $output.Result.Trim()
        if (!$line -or $line.Length -gt 8192 -or $line -match '[\r\n]') {
            throw ('No valid response from the fixed-entry helper. SSH exit code: ' + $process.ExitCode)
        }
        try { $result = $line | ConvertFrom-Json -ErrorAction Stop }
        catch { throw 'The fixed-entry helper returned invalid JSON.' }
        if ($result.version -ne 1 -or $result.ok -isnot [bool]) {
            throw 'The fixed-entry helper returned an unsupported response.'
        }
        if (!$result.ok -or $process.ExitCode -ne 0) {
            $reason = if ($result.error -is [string] -and $result.error -match '\A[a-z_]{1,40}\z') { $result.error } else { 'request_unconfirmed' }
            throw ('Remote fixed-entry request failed: ' + $reason)
        }
        if ($result.port -ne $RemotePort) { throw 'The fixed-entry result reported the wrong port.' }
        return $result
    }
    finally {
        if ($started -and !$process.HasExited) {
            $process.Kill()
            [void]$process.WaitForExit(3000)
        }
        $process.Dispose()
    }
}

$portText = $RemotePort.ToString([Globalization.CultureInfo]::InvariantCulture)
$common = @('--port', $portText, '--sha256', $relayHash)
if ($Action -eq 'Install') {
    $installed = Invoke-FixedEntryPython -Source $installer -InputPath $relay -Arguments $common
    if ($installed.sha256 -cne $relayHash -or $installed.pid -le 0 -or
        $installed.helper_path -notmatch ('\A/.+/\.catunnel/fixed-entry/' + $portText + '/relay\.py\z') -or
        $installed.runtime_path -cne ($installed.helper_path.Substring(0, $installed.helper_path.Length - 8) + 'r')) {
        throw 'Installer returned an inconsistent helper identity.'
    }
    $verified = Invoke-FixedEntryPython -Source $manager -InputPath $installer -Arguments (@('--action', 'status') + $common)
    if ($verified.state -ne 'running' -or $verified.pid -ne $installed.pid -or $null -ne $verified.active_generation) {
        throw 'The fixed-entry relay did not verify as an idle helper after installation.'
    }
    $verified | Add-Member -NotePropertyName reused -NotePropertyValue $installed.reused
    $verified
}
else {
    $request = @('--action', $Action.ToLowerInvariant()) + $common
    if ($Action -eq 'Stop') { $request += @('--expected-epoch', $ExpectedEpoch) }
    Invoke-FixedEntryPython -Source $manager -InputPath $installer -Arguments $request
}
