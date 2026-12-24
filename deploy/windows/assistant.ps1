# The assistant on this computer, started and stopped from one place: the desktop's "TKS Assistant" shortcut opens it as
# a menu, and it takes a command too:
#   assistant.ps1 start | stop | status | open | talk
# `talk` is the switch of the desktop's "TKS Talk" shortcut: it starts the assistant if it is stopped and opens a window
# of its own that listens and answers aloud, and closes that window when it is open, which leaves the assistant running.
# Starting runs the scheduled task "TKS Assistant" (install.ps1), so every program runs in the signed-in session whoever
# asks, and waits until the chat answers. Nothing starts the assistant by itself.
param([ValidateSet('', 'start', 'stop', 'status', 'open', 'talk')] [string] $Command = '')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot
$chat = 'http://127.0.0.1:8083'
# The browser profile of the talking window: its own, so the microphone allowed there is allowed to nothing else, and so
# the window's switches apply, which a browser already running would ignore.
$talkProfile = Join-Path $root 'talk-window'
$programs = [ordered]@{ 'llama-server' = 'model server'; 'tks-assistant' = 'harness'; 'tks-assistant-front' = 'front'; 'tks-voice' = 'speech' }

function Running { @(Get-Process -Name @($programs.Keys) -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) }) }

# Ready is the model loaded (llama-server answers its health only then) and the harness holding the agent's definition.
function Ready {
    (curl.exe -s --connect-timeout 1 --max-time 2 'http://127.0.0.1:8081/health') -match '"ok"' -and
    (curl.exe -s --connect-timeout 1 --max-time 2 "$chat/health") -match '"registered":true'
}

function Show-Status {
    $running = Running
    foreach ($name in $programs.Keys) {
        $p = $running | Where-Object { $_.ProcessName -eq $name } | Select-Object -First 1
        "  {0,-13} {1}" -f $programs[$name], $(if ($p) { "running ({0:N0} MB)" -f ($p.WorkingSet64 / 1MB) } else { 'stopped' })
    }
    "  {0,-13} {1}" -f 'chat', $(if (Ready) { "ready at $chat" } else { 'not answering' })
    "  {0,-13} {1}" -f 'graphics card', ((nvidia-smi --query-gpu=memory.used,memory.total --format=csv,noheader) -replace ',', ' of')
}

function Start-Assistant {
    if (Ready) { "The assistant is already running."; return }
    Start-ScheduledTask -TaskName 'TKS Assistant'
    Write-Host -NoNewline "Starting (the model takes about a minute to load)"
    $deadline = (Get-Date).AddMinutes(4)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        if (Ready) { Write-Host ""; "Ready at $chat"; return }
        Write-Host -NoNewline "."
    }
    Write-Host ""
    "Not ready after four minutes; the logs are in $root\logs."
}

function Talk-Window {
    @(Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($talkProfile) -and -not $_.CommandLine.Contains('--type=') } |
        ForEach-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue } |
        Where-Object { $_.MainWindowHandle -ne 0 })
}

function Close-Talk { Talk-Window | ForEach-Object { $null = $_.CloseMainWindow() } }

function Switch-Talk {
    if ((Talk-Window).Count -gt 0) { Close-Talk; "Stopped listening. The assistant is still running."; return }
    Start-Assistant
    if (-not (Ready)) { return }
    # The page asks once what the assistant hears and speaks, so the speech daemon answers before the window opens.
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and (curl.exe -s --connect-timeout 1 --max-time 2 "$chat/speech") -notmatch '"hear":true') { Start-Sleep -Milliseconds 500 }
    $edge = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe' -ErrorAction SilentlyContinue).'(default)'
    if (-not $edge) { Start-Process "$chat/?talk"; "Press Talk in the chat."; return }
    # It plays with no press, and goes on listening behind the windows the assistant works in.
    Start-Process $edge -ArgumentList "--app=$chat/?talk", "--user-data-dir=`"$talkProfile`"", '--window-size=460,720',
        '--no-first-run', '--no-default-browser-check', '--disable-background-mode', '--autoplay-policy=no-user-gesture-required',
        '--disable-background-timer-throttling', '--disable-backgrounding-occluded-windows', '--disable-renderer-backgrounding'
    "Listening. Allow the microphone if the window asks; closing it stops the listening."
}

function Stop-Assistant {
    Close-Talk
    if ((Running).Count -eq 0) { "The assistant is not running."; return }
    & (Join-Path $root 'stop.ps1')
    "Stopped."
}

switch ($Command) {
    'start' { Start-Assistant; return }
    'stop' { Stop-Assistant; return }
    'status' { Show-Status; return }
    'open' { Start-Process $chat; return }
    'talk' { Switch-Talk; Start-Sleep -Seconds 2; return }
}

# No command: a menu until the person leaves it.
$Host.UI.RawUI.WindowTitle = 'TKS Assistant'
while ($true) {
    ""
    "TKS Assistant"
    Show-Status
    ""
    "  [1] Start   [2] Stop   [3] Open the chat   [4] Talk (on/off)   [5] Refresh   [Q] Quit"
    switch ((Read-Host 'Choose').Trim().ToLowerInvariant()) {
        '1' { Start-Assistant }
        '2' { Stop-Assistant }
        '3' { if (Ready) { Start-Process $chat } else { "The assistant is not running; start it first." } }
        '4' { Switch-Talk }
        '5' { }
        'q' { return }
        default { "Choose 1, 2, 3, 4, 5 or Q." }
    }
}
