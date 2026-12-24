# Stops the assistant and removes the scheduled task and the desktop shortcuts. The folder, its settings and logs, and the
# harness's state in %LOCALAPPDATA%\tks-assistant are left.
& (Join-Path $PSScriptRoot 'stop.ps1')
Unregister-ScheduledTask -TaskName 'TKS Assistant' -Confirm:$false -ErrorAction SilentlyContinue
foreach ($name in 'TKS Assistant', 'TKS Talk') {
    Remove-Item (Join-Path ([Environment]::GetFolderPath('Desktop')) "$name.lnk") -ErrorAction SilentlyContinue
}
