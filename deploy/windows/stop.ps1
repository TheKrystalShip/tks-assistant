# Stops the assistant on this machine: run.ps1, then every program it started (each under this folder), and waits until
# they have ended, which for the model server is once it has handed the card back. An agent the harness started ends with
# it, when its standard input closes.
$root = $PSScriptRoot
Get-CimInstance Win32_Process |
    Where-Object { $_.Name -eq 'powershell.exe' -and $_.CommandLine -like "*$root\run.ps1*" } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
$started = @(Get-CimInstance Win32_Process |
    Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) })
$started | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
$deadline = (Get-Date).AddSeconds(30)
while ((Get-Date) -lt $deadline -and @($started | Where-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue }).Count -gt 0) {
    Start-Sleep -Milliseconds 250
}
