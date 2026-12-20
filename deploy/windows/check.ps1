# Checks the assistant this folder runs, as it runs now: every program up in the signed-in session, the model server
# refusing a caller without its key, the chat page served, the guards refusing pages of other sites and browsers at the
# harness, the state in the account's profile, and a harness killed outright leaving no agent behind and coming back.
# With -Tool, also asks the agent a question and checks that the model called that tool to answer it:
#   .\check.ps1 -Tool what_time -Ask "What time is it on this computer? Use your tools."
param([string] $Tool = '', [string] $Ask = '')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$failures = 0
function Check([string] $what, [bool] $ok) { if ($ok) { "  ok    $what" } else { "  FAIL  $what"; $script:failures++ } }
function Status([string[]] $arguments) { curl.exe -s -o NUL -w '%{http_code}' --max-time 10 @arguments }

$model = 'http://127.0.0.1:8081'; $harness = 'http://127.0.0.1:8082'; $front = 'http://127.0.0.1:8083'
$health = curl.exe -s --max-time 5 "$front/health" | ConvertFrom-Json
$agent = @($health.agents.PSObject.Properties.Name)[0]
"The assistant, agent '$agent':"
Check "the front says the harness holds the agent's definition" ($health.registered -eq $true)
$session = (Get-Process -Id $PID).SessionId
foreach ($name in 'llama-server', 'tks-assistant', 'tks-assistant-front') {
    $p = Get-Process $name -ErrorAction SilentlyContinue
    Check "$name runs in a signed-in session (session $($p.SessionId -join ','))" ($null -ne $p -and ($p.SessionId | Where-Object { $_ -ne 0 }).Count -eq @($p).Count)
}

"The model server:"
Check "a completion without the key is refused (401)" ((Status @('-X', 'POST', '-H', 'Content-Type: application/json', '-d', '{}', "$model/v1/chat/completions")) -eq '401')

"The page and the guards:"
Check "the page is served at the front's address (200)" ((Status @('-H', 'Sec-Fetch-Site: none', "$front/")) -eq '200')
Check "the front refuses another site's page (403)" ((Status @('-H', 'Origin: https://evil.example', "$front/conversations")) -eq '403')
Check "the front refuses another site's page with no origin (403)" ((Status @('-H', 'Sec-Fetch-Site: cross-site', "$front/conversations")) -eq '403')
Check "the front refuses a host beyond this computer (403)" ((Status @('-H', 'Host: rebound.example', "$front/conversations")) -eq '403')
Check "the harness refuses any page (403)" ((Status @('-H', "X-Assistant-Agent: $agent", '-H', "Origin: $front", "$harness/people/local/conversations")) -eq '403')
Check "the harness refuses a browser with no origin (403)" ((Status @('-H', "X-Assistant-Agent: $agent", '-H', 'Sec-Fetch-Site: none', "$harness/people/local/conversations")) -eq '403')

if ($Tool) {
    "A turn:"
    $conversation = 'check-' + [Guid]::NewGuid().ToString('N')
    $body = Join-Path $env:TEMP "$conversation.json"
    @{ prompt = $Ask; conversationId = $conversation; messageId = [Guid]::NewGuid().ToString('N') } | ConvertTo-Json -Compress | Set-Content -Encoding ASCII $body
    $turn = curl.exe -s --max-time 180 -H "Origin: $front" -H 'Content-Type: application/json' --data-binary "@$body" "$front/turn" | ConvertFrom-Json
    Remove-Item $body
    "        reply: $($turn.text)"
    $held = curl.exe -s --max-time 10 -H "X-Assistant-Agent: $agent" "$harness/people/local/conversations/$conversation"
    Check "the model called $Tool to answer" ($held -match [regex]::Escape($Tool))
}

"State and lifecycle:"
Check "the state is in the account's profile" (Test-Path (Join-Path $env:LOCALAPPDATA 'tks-assistant\assistant.db'))
$h = Get-Process tks-assistant
$children = @(Get-CimInstance Win32_Process | Where-Object { $_.ParentProcessId -eq $h.Id -and $_.Name -ne 'conhost.exe' })
$agents = @($children | ForEach-Object { $c = $_.ProcessId; Get-CimInstance Win32_Process | Where-Object { $_.ParentProcessId -eq $c } }) + $children
taskkill /F /PID $h.Id | Out-Null
$deadline = (Get-Date).AddSeconds(20)
while ((Get-Date) -lt $deadline -and @($agents | Where-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue }).Count -gt 0) { Start-Sleep -Milliseconds 500 }
Check "a harness killed outright leaves none of its $($agents.Count) agent process(es)" (@($agents | Where-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue }).Count -eq 0)
$deadline = (Get-Date).AddSeconds(90); $back = $false
while ((Get-Date) -lt $deadline) { Start-Sleep -Seconds 2; if ((curl.exe -s --connect-timeout 1 --max-time 2 "$front/health") -match '"registered":true') { $back = $true; break } }
Check "run.ps1 starts the harness again and it reads the agent again" $back

""
if ($failures -eq 0) { "Every check passed." } else { "$failures check(s) failed."; exit 1 }
