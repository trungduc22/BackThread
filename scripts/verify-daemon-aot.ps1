[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Publish,
    [Parameter(Mandatory)][string]$Output,
    [ValidateRange(30, 600)][int]$SoakSeconds = 120,
    [switch]$SkipAudio
)

$ErrorActionPreference = 'Stop'
$publishRoot = (Resolve-Path -LiteralPath $Publish).Path
$exe = Join-Path $publishRoot 'BackThread.Daemon.exe'
$outDir = (New-Item -ItemType Directory -Force -Path $Output).FullName
$testRoot = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('backthread-g3-' + [guid]::NewGuid().ToString('N')))
$files = @(Get-ChildItem -LiteralPath $publishRoot -File -Recurse | Where-Object Extension -ne '.pdb')
$forbidden = '(?i)^(coreclr|clrjit|hostfxr|hostpolicy|microsoft\.aspnetcore.*|naudio.*|system\.windows\.forms.*|system\.drawing\.common|microsoft\.ui\.xaml.*)\.dll$'
$shippedForbidden = @($files | Where-Object Name -match $forbidden | ForEach-Object Name)
$bytes = ($files | Measure-Object -Property Length -Sum).Sum
$exeHash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash

function Invoke-Daemon([string[]]$Arguments, [string]$Name) {
    $stdout = Join-Path $outDir "$Name.json"
    $stderr = Join-Path $outDir "$Name.stderr.log"
    $child = Start-Process -FilePath $exe -ArgumentList $Arguments -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    if ($child.ExitCode -ne 0) { throw "$Name failed with exit $($child.ExitCode). See $stdout and $stderr." }
    Get-Content -LiteralPath $stdout -Raw | ConvertFrom-Json
}

function Quote-Arg([string]$Value) {
    '"' + $Value + '"'
}

function Stop-IsolatedDaemon($Invocation) {
    try {
        $stop = Start-Process -FilePath $exe -ArgumentList @('--control-stop', '--data-directory', (Quote-Arg $Invocation.Data)) -WindowStyle Hidden -Wait -PassThru
        if ($stop.ExitCode -ne 0) { throw "Signed shutdown failed with exit $($stop.ExitCode)." }
        if (!$Invocation.Process.WaitForExit(10000)) { throw 'Daemon did not exit after signed shutdown.' }
        if ($Invocation.Process.ExitCode -ne 0) { throw "Daemon exited with code $($Invocation.Process.ExitCode)." }
    }
    finally {
        if (!$Invocation.Process.HasExited) { $Invocation.Process.Kill(); $Invocation.Process.WaitForExit() }
        $Invocation.Process.Dispose()
    }
}

function Start-IsolatedDaemon([string]$Label) {
    $ready = Join-Path $testRoot.FullName "$Label.ready.json"
    $data = Join-Path $testRoot.FullName 'profile'
    $argsForChild = @('--no-tray', '--data-directory', (Quote-Arg $data), '--ready-file', (Quote-Arg $ready))
    $begin = [DateTimeOffset]::UtcNow
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $child = Start-Process -FilePath $exe -ArgumentList $argsForChild -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $outDir "$Label.stdout.log") -RedirectStandardError (Join-Path $outDir "$Label.stderr.log")
    try {
        while (!(Test-Path -LiteralPath $ready)) {
            if ($child.HasExited) { throw "$Label exited early with code $($child.ExitCode)." }
            if ($watch.Elapsed.TotalSeconds -gt 15) { throw "$Label did not report readiness." }
            Start-Sleep -Milliseconds 5
        }
        $state = Get-Content -LiteralPath $ready -Raw | ConvertFrom-Json
        if ($state.pid -ne $child.Id -or $state.nativeAot -ne $true) { throw 'Invalid daemon readiness marker.' }
        $utc = [DateTimeOffset]$state.utc
        [pscustomobject]@{ Process = $child; Data = $data; Milliseconds = ($utc - $begin).TotalMilliseconds }
    }
    catch {
        if (!$child.HasExited) { $child.Kill(); $child.WaitForExit() }
        $child.Dispose()
        throw
    }
}

$started = $null
try {
    $runs = @()
    foreach ($label in @('cold','warm-1','warm-2','warm-3','warm-4','warm-5')) {
        $started = Start-IsolatedDaemon $label
        $runs += [pscustomobject]@{ Name = $label; Milliseconds = $started.Milliseconds }
        Stop-IsolatedDaemon $started
        $started = $null
    }
    $warm = @($runs | Select-Object -Skip 1 | ForEach-Object Milliseconds | Sort-Object)
    $started = Start-IsolatedDaemon 'idle'
    Start-Sleep -Seconds 5
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $cpu = $started.Process.TotalProcessorTime.TotalMilliseconds
    $idle = @()
    $loaded = @($started.Process.Modules | ForEach-Object ModuleName | Sort-Object -Unique)
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 1
        $started.Process.Refresh()
        $idle += [pscustomobject]@{
            ElapsedSeconds = $watch.Elapsed.TotalSeconds
            CpuMilliseconds = $started.Process.TotalProcessorTime.TotalMilliseconds - $cpu
            PrivateBytes = $started.Process.PrivateMemorySize64
            Handles = $started.Process.HandleCount
        }
    }
    $loaded += @($started.Process.Modules | ForEach-Object ModuleName)
    $loaded = @($loaded | Sort-Object -Unique)
    Stop-IsolatedDaemon $started
    $started = $null
    $smoke = Invoke-Daemon @('--smoke-test','--require-native-aot') 'ipc'
    $audio = $null
    if (!$SkipAudio) { $audio = Invoke-Daemon @('--audio-probe','--seconds',"$SoakSeconds") 'audio-soak' }
    $ram = @($idle | ForEach-Object PrivateBytes | Sort-Object)
    $cpuPct = 100 * $idle[-1].CpuMilliseconds / (1000 * $idle[-1].ElapsedSeconds * [Environment]::ProcessorCount)
    $loadedForbidden = @($loaded | Where-Object { $_ -match $forbidden })
    $result = [ordered]@{
        os = (Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber)
        cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1 -ExpandProperty Name)
        logicalProcessors = [Environment]::ProcessorCount
        executableSha256 = $exeHash
        startupDefinition = 'Elapsed wall time from process launch to ready marker after signed pipe startup and HostRuntime invocation. Cold is first launch with a new isolated profile. OS caches are uncontrolled.'
        startupRuns = $runs
        warmMedianMs = $warm[2]
        deployableBytes = $bytes
        deployableMiB = $bytes / 1MB
        idleCpuPercent = $cpuPct
        medianIdlePrivateMiB = ($ram[29] + $ram[30]) / (2 * 1MB)
        peakIdlePrivateMiB = $ram[-1] / 1MB
        idleSamples = $idle
        loadedModules = $loaded
        forbiddenShipped = $shippedForbidden
        forbiddenLoaded = $loadedForbidden
        nativeAot = $smoke.nativeAot
        audio = $audio
        checks = [ordered]@{
            deployable = $bytes -le 12MB
            cold = $runs[0].Milliseconds -le 300
            idleRam = $ram[-1] -le 20MB
            idleCpu = $cpuPct -le 0.1
            noForbiddenModules = ($shippedForbidden.Count + $loadedForbidden.Count) -eq 0
            loopbackAndRecovery = if ($null -ne $audio) { $audio.verifiedReopens -gt 0 -and $audio.nonzeroBytes -gt 0 } else { $null }
            soakResources = if ($null -ne $audio) { $audio.stableResources } else { $null }
        }
    }
    $result | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $outDir 'T3-02_RUNTIME.json') -Encoding UTF8
    $result.checks | ConvertTo-Json
    if (@($result.checks.Values | Where-Object { $_ -eq $false }).Count -gt 0) { throw 'One or more acceptance checks failed. See T3-02_RUNTIME.json.' }
}
finally {
    if ($null -ne $started -and !$started.Process.HasExited) { $started.Process.Kill(); $started.Process.WaitForExit() }
    # Only this invocation's GUID-named, directly created temporary directory is removed.
    $full = [IO.Path]::GetFullPath($testRoot.FullName)
    $parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if ((Split-Path -Parent $full).TrimEnd('\') -eq $parent.TrimEnd('\') -and (Split-Path -Leaf $full) -match '^backthread-g3-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
