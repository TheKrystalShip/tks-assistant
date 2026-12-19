# Stops the assistant and removes the scheduled task. The folder, its settings and logs, and the harness's state in
# %LOCALAPPDATA%\tks-assistant are left.
& (Join-Path $PSScriptRoot 'stop.ps1')
Unregister-ScheduledTask -TaskName 'TKS Assistant' -Confirm:$false -ErrorAction SilentlyContinue
