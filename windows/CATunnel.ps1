#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A[A-Za-z0-9_][A-Za-z0-9._-]*@[A-Za-z0-9][A-Za-z0-9.-]*\z')]
    [string]$Destination,
    [ValidateRange(1, 65535)][int]$SshPort = 22,
    [ValidateRange(1, 65535)][int]$ProxyPort = 7890,
    [ValidateRange(1024, 65535)][int]$RemotePort = 17892,
    [string]$IdentityFile,
    [string]$LogDirectory = (Join-Path $env:LOCALAPPDATA 'CATunnel-Windows\Logs')
)

$ErrorActionPreference = 'Stop'
$sshPath = Join-Path $env:WINDIR 'System32\OpenSSH\ssh.exe'
if (-not (Test-Path -LiteralPath $sshPath -PathType Leaf)) { throw 'Windows OpenSSH Client not found.' }

$sshOptions = @('-F', 'none', '-p', $SshPort, '-n', '-T', '-a', '-x', '-o', 'BatchMode=yes',
    '-o', 'StrictHostKeyChecking=yes', '-o', 'ConnectTimeout=8')
if ($IdentityFile) {
    $identity = Get-Item -LiteralPath $IdentityFile
    if ($identity -isnot [System.IO.FileInfo]) { throw 'IdentityFile must be a file.' }
    $sshOptions += @('-o', 'IdentitiesOnly=yes', '-i', ('"{0}"' -f $identity.FullName))
}

$logRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LogDirectory)
$sessionDirectory = $null
$tunnel = $null

function Test-ProxyPort {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $connection = $client.ConnectAsync('127.0.0.1', $ProxyPort)
        return ($connection.Wait(1500) -and $client.Connected)
    } catch { return $false } finally { $client.Dispose() }
}

function Write-SessionEvent([string]$Message) {
    Add-Content -LiteralPath (Join-Path $sessionDirectory 'session.log') -Encoding UTF8 `
        -Value ('{0:o} {1}' -f (Get-Date), $Message)
}

function Stop-OwnedProcess([System.Diagnostics.Process]$Child) {
    if (-not $Child.HasExited) {
        try { $Child.Kill() } catch [System.InvalidOperationException] {
            if (-not $Child.HasExited) { throw }
        }
        $Child.WaitForExit()
    }
}

function Start-SshProcess([string[]]$Options, [string]$LogName) {
    $child = Start-Process -FilePath $sshPath -ArgumentList ($Options -join ' ') -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $sessionDirectory "$LogName.out.log") `
        -RedirectStandardError (Join-Path $sessionDirectory "$LogName.err.log")
    if (-not $child.HasExited) { $null = $child.Handle }
    $child
}

function Show-PortStatus {
    Write-Host ('Local 127.0.0.1:{0} TCP reachable: {1} (not an HTTP proxy test)' -f $ProxyPort, (Test-ProxyPort))
    if ($null -eq $tunnel -or $tunnel.HasExited) {
        Write-Host 'Remote not checked: no active tunnel process.'
        return
    }

    $checkOptions = $sshOptions + @('-o', 'ClearAllForwardings=yes', '--', $Destination,
        ("ss -H -ltn 'sport = :{0}'" -f $RemotePort))
    $check = Start-SshProcess $checkOptions 'remote-check'
    try {
        if (-not $check.WaitForExit(15000)) {
            Write-Warning 'Remote port check timed out.'
            Write-SessionEvent 'Remote port check timed out.'
            return
        }
        if ($check.ExitCode -ne 0) {
            Write-Warning ('Remote check failed (exit {0}); see remote-check.err.log.' -f $check.ExitCode)
            Write-SessionEvent ('Remote check failed (exit {0}).' -f $check.ExitCode)
            return
        }

        $rows = Get-Content -LiteralPath (Join-Path $sessionDirectory 'remote-check.out.log')
        $endpoints = @($rows | Where-Object { $_ -match '\S' } | ForEach-Object { ($_.Trim() -split '\s+')[3] })
        if (-not $endpoints.Count) {
            Write-Host "Remote port $RemotePort is not listening."
        } elseif ($endpoints | Where-Object { $_ -notmatch '\A(?:127\.0\.0\.1|\[::1\]):\d+\z' }) {
            Stop-OwnedProcess $tunnel
            Write-Warning 'A non-loopback listener was found. This tunnel was stopped; check sshd GatewayPorts.'
        } else {
            Write-Host 'Remote loopback listener found. This does not prove the proxy works end to end.'
        }
        Write-Host ('Remote listeners: {0}' -f ($endpoints -join ', '))
        Write-SessionEvent ('Remote listeners: {0}' -f ($endpoints -join ', '))
    } finally {
        Stop-OwnedProcess $check
        $check.Dispose()
    }
}

try {
    Write-Host "CATunnel Windows | $Destination (SSH $SshPort) | remote $RemotePort -> local $ProxyPort"
    Write-Host 'Use only a trusted server with sshd GatewayPorts set to no or clientspecified.'
    while ($true) {
        if ($null -ne $tunnel -and $tunnel.HasExited) {
            Write-Host ('SSH exited (code {0}). Use 4 to see logs.' -f $tunnel.ExitCode)
            Write-SessionEvent ('SSH exited (code {0}).' -f $tunnel.ExitCode)
            $tunnel.Dispose()
            $tunnel = $null
        }
        $choice = Read-Host '1 Connect | 2 Disconnect | 3 Check ports | 4 Logs | 0 Exit'
        try {
            switch ($choice) {
                '1' {
                    if ($null -ne $tunnel) { Write-Host 'SSH is already running.'; continue }
                    if (-not (Test-ProxyPort)) {
                        Write-Host "Local 127.0.0.1:$ProxyPort is not reachable. Start the proxy first."
                        continue
                    }
                    $directoryName = '{0:yyyyMMdd-HHmmss}-{1}' -f (Get-Date), [guid]::NewGuid().ToString('N')
                    $sessionDirectory = Join-Path $logRoot $directoryName
                    [void][System.IO.Directory]::CreateDirectory($sessionDirectory)
                    $forwarding = '127.0.0.1:{0}:127.0.0.1:{1}' -f $RemotePort, $ProxyPort
                    $connectOptions = $sshOptions + @('-v', '-N', '-o', 'ExitOnForwardFailure=yes',
                        '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3', '-R', $forwarding,
                        '--', $Destination)
                    $tunnel = Start-SshProcess $connectOptions 'ssh'
                    Write-SessionEvent ('Started SSH process {0}.' -f $tunnel.Id)
                    Write-Host 'SSH started; forwarding is not yet verified. Use 3 to check ports or 4 for logs.'
                }
                '2' {
                    if ($null -eq $tunnel) { Write-Host 'No tunnel to disconnect.'; continue }
                    Stop-OwnedProcess $tunnel
                    $tunnel.Dispose()
                    $tunnel = $null
                    Write-SessionEvent 'Disconnected.'
                    Write-Host 'Disconnected.'
                }
                '3' { Show-PortStatus }
                '4' {
                    if (-not $sessionDirectory) { Write-Host 'No SSH session logs yet.'; continue }
                    Write-Host "Logs: $sessionDirectory"
                    Get-Content -LiteralPath (Join-Path $sessionDirectory 'ssh.err.log') -Tail 25
                }
                '0' { return }
                default { Write-Host 'Choose 0, 1, 2, 3 or 4.' }
            }
        } catch { Write-Warning $_.Exception.Message }
    }
} finally {
    if ($null -ne $tunnel) {
        Stop-OwnedProcess $tunnel
        $tunnel.Dispose()
        Write-SessionEvent 'Stopped SSH on exit.'
    }
}
