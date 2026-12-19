# Starts the assistant on this machine and keeps it running: the model server, the harness, the front and the speech
# daemon (tks-voice, when it is installed in voice\), each started again when it exits. Run by the scheduled task
# "TKS Assistant" (install.ps1) when the person starts the assistant (assistant.ps1), so every program runs in their own
# session: an agent the harness starts as its child, such as one that drives the desktop, runs there too. Each program's
# output goes to logs\<name>.log beside this script, the previous run's kept as <name>.log.1.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$logs = Join-Path $root 'logs'
New-Item -ItemType Directory -Force $logs | Out-Null
$runLog = Join-Path $logs 'run.log'

function Say([string] $line) { Add-Content -Path $runLog -Value ("{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $line) }

# settings.env: KEY=VALUE lines into this process's environment, which every program inherits. A model's path, the
# page's directory or the speech socket that is not absolute is beside this script.
$settings = Join-Path $root 'settings.env'
if (-not (Test-Path $settings)) { Say "No settings.env beside run.ps1; copy settings.env.example."; exit 1 }
foreach ($line in Get-Content $settings) {
    if ($line -match '^\s*(#|$)') { continue }
    $name, $value = $line -split '=', 2
    $name = $name.Trim(); $value = $value.Trim()
    if ($name -in 'LLAMA_ARG_MODEL', 'LLAMA_ARG_MMPROJ', 'LLAMA_ARG_SPEC_DRAFT_MODEL', 'Front__PageDirectory', 'Speech__SocketPath', 'Speech__ModelPath', 'Speech__TurnModelPath', 'Speech__SpeechModelPath' -and -not [IO.Path]::IsPathRooted($value)) {
        $value = Join-Path $root $value
    }
    [Environment]::SetEnvironmentVariable($name, $value, 'Process')
}

# llama.cpp's CUDA runtime (cuBLAS, cudart) beside its server is the one on this computer, and whisper's CUDA build
# in the speech daemon loads the same libraries: the folder is on every program's search path.
[Environment]::SetEnvironmentVariable('PATH', (Join-Path $root 'llama.cpp') + ';' + $env:PATH, 'Process')

# The model server's key, made once beside this script: llama-server answers any page's origin, so without a key every
# site open in a browser on this computer could use the model. The harness presents it; nothing else is given it.
$keyFile = Join-Path $root 'model-server.key'
if (-not (Test-Path $keyFile)) {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    Set-Content -Path $keyFile -Value (($bytes | ForEach-Object { $_.ToString('x2') }) -join '') -Encoding ASCII -NoNewline
}
[Environment]::SetEnvironmentVariable('LLAMA_ARG_API_KEY_FILE', $keyFile, 'Process')
[Environment]::SetEnvironmentVariable('Llm__LlamaCpp__ApiKey', (Get-Content $keyFile -Raw).Trim(), 'Process')

# The model server's flags that are not settings: hotrod's (deploy/model-server/tks-model-server.service).
$llamaFlags = '--jinja -r "</s>" -ngl 999 --cache-type-k q8_0 --cache-type-v q8_0 --flash-attn on -b 2048 -ub 1280 ' +
    '--spec-draft-n-ubatch 512 --cache-ram 0 --ctx-checkpoints 4 --context-shift --keep 4 --no-ui'

$programs = @(
    @{ Name = 'model-server'; File = Join-Path $root 'llama.cpp\llama-server.exe'; Arguments = $llamaFlags; Directory = Join-Path $root 'llama.cpp' },
    @{ Name = 'harness'; File = Join-Path $root 'harness\tks-assistant.exe'; Arguments = $null; Directory = Join-Path $root 'harness' },
    @{ Name = 'front'; File = Join-Path $root 'front\tks-assistant-front.exe'; Arguments = $null; Directory = Join-Path $root 'front' },
    @{ Name = 'voice'; File = Join-Path $root 'voice\tks-voice.exe'; Arguments = $null; Directory = Join-Path $root 'voice' }
)

function Start-Program($program) {
    $log = Join-Path $logs "$($program.Name).log"
    foreach ($kept in $log, "$log.err") { if (Test-Path $kept) { Move-Item -Force $kept "$kept.1" } }
    $start = @{
        FilePath = $program.File; WorkingDirectory = $program.Directory; WindowStyle = 'Hidden'; PassThru = $true
        RedirectStandardOutput = $log; RedirectStandardError = "$log.err"
    }
    if ($program.Arguments) { $start.ArgumentList = $program.Arguments }
    $program.Process = Start-Process @start
    # Holding the handle keeps the exit code readable once the program has ended.
    $null = $program.Process.Handle
    $program.Started = Get-Date
    Say "started $($program.Name) as process $($program.Process.Id)"
}

Say "starting in session $((Get-Process -Id $PID).SessionId)"
foreach ($program in $programs) {
    if (-not (Test-Path $program.File)) { Say "$($program.Name) is not installed at $($program.File); it is left out" ; $program.Missing = $true; continue }
    Start-Program $program
}

# A program that exits is started again; one that keeps failing within a minute of starting waits longer each time.
while ($true) {
    Start-Sleep -Seconds 2
    foreach ($program in $programs) {
        if ($program.Missing -or -not $program.Process.HasExited) { continue }
        $quick = ((Get-Date) - $program.Started).TotalSeconds -lt 60
        $program.Failures = if ($quick) { [int]$program.Failures + 1 } else { 0 }
        $wait = [Math]::Min(60, 3 * [Math]::Pow(2, [Math]::Max(0, $program.Failures - 1)))
        Say "$($program.Name) exited with code $($program.Process.ExitCode); starting it again in $wait seconds"
        Start-Sleep -Seconds $wait
        Start-Program $program
    }
}
