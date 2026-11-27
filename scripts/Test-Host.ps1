#Requires -Version 7.0

param(
    [Parameter(Mandatory)]
    [string] $ExecutablePath
)

$ErrorActionPreference = 'Stop'
$binary = (Resolve-Path -LiteralPath $ExecutablePath).Path
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
try {
    $listener.Start()
    $port = ([System.Net.IPEndPoint] $listener.LocalEndpoint).Port
}
finally {
    $listener.Stop()
}

$baseUri = "http://127.0.0.1:$port"
$logDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "CC2Moonraker-smoke-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $logDirectory | Out-Null
$stdout = Join-Path $logDirectory 'stdout.log'
$stderr = Join-Path $logDirectory 'stderr.log'
$isolatedBinary = Join-Path $logDirectory (Split-Path -Leaf $binary)
Copy-Item -LiteralPath $binary -Destination $isolatedBinary
if (-not $IsWindows) {
    & chmod +x $isolatedBinary
    if ($LASTEXITCODE -ne 0) { throw 'Could not preserve executable permissions.' }
}
$client = [System.Net.Http.HttpClient]::new()
$client.Timeout = [TimeSpan]::FromSeconds(2)
$process = $null
$passed = $false

try {
    $process = Start-Process -FilePath $isolatedBinary -ArgumentList @('--urls', $baseUri) `
        -WorkingDirectory $logDirectory -PassThru `
        -Environment @{ Bridge__PrinterHost = ''; Bridge__ApiKey = ''; Bridge__DataDirectory = (Join-Path $logDirectory 'data') } `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr

    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    $health = $null
    $lastFailure = 'No response.'

    while ($timer.Elapsed.TotalSeconds -lt 30) {
        if ($process.HasExited) {
            throw "Host exited before becoming ready (exit code $($process.ExitCode))."
        }

        try {
            $response = $client.GetAsync("$baseUri/healthz").GetAwaiter().GetResult()
        }
        catch [System.Net.Http.HttpRequestException] {
            $lastFailure = $_.Exception.Message
            Start-Sleep -Milliseconds 250
            continue
        }
        catch [System.Threading.Tasks.TaskCanceledException] {
            $lastFailure = $_.Exception.Message
            Start-Sleep -Milliseconds 250
            continue
        }

        try {
            $response.EnsureSuccessStatusCode() | Out-Null
            $health = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        }
        finally {
            $response.Dispose()
        }
        break
    }

    if ($null -eq $health) {
        throw "Host did not become ready within 30 seconds. $lastFailure"
    }
    if ($health.status -ne 'ok') {
        throw 'Unexpected host liveness response.'
    }

    $page = $client.GetStringAsync("$baseUri/").GetAwaiter().GetResult()
    if ($page -notmatch 'Mainsail') {
        throw 'The isolated executable did not serve its embedded Mainsail frontend.'
    }
    $metadata = $client.GetStringAsync("$baseUri/server/info").GetAwaiter().GetResult() | ConvertFrom-Json
    if ($metadata.result.klippy_connected -ne $false -or $metadata.result.klippy_state -ne 'disconnected') {
        throw 'An unconfigured host must not claim printer connectivity.'
    }

    $passed = $true
    Write-Output "Host smoke test passed: $binary"
}
finally {
    $client.Dispose()
    if ($null -ne $process) {
        if (-not $process.HasExited) {
            $process.Kill($true)
        }
        $process.WaitForExit()
        $process.Dispose()
    }
    foreach ($log in @($stdout, $stderr)) {
        if (Test-Path -LiteralPath $log) {
            if (-not $passed) {
                Get-Content -LiteralPath $log | Write-Host
            }
            Remove-Item -LiteralPath $log
        }
    }
    Remove-Item -LiteralPath $isolatedBinary
    $data = Join-Path $logDirectory 'data'
    if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force }
    Remove-Item -LiteralPath $logDirectory
}
