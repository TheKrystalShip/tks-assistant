# Registers the scheduled task "TKS Assistant": run.ps1, with no window, when the account running this signs in, in that
# signed-in session and with that account's rights, never elevated. Start-ScheduledTask "TKS Assistant" starts it now.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
# The account as Windows names it (MACHINE\user): over ssh, USERDOMAIN reads WORKGROUP, which names no account.
$account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
if (-not (Test-Path (Join-Path $root 'settings.env'))) { Copy-Item (Join-Path $root 'settings.env.example') (Join-Path $root 'settings.env') }
$action = New-ScheduledTaskAction -Execute 'wscript.exe' -Argument ('"{0}"' -f (Join-Path $root 'run-hidden.vbs')) -WorkingDirectory $root
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $account
$principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'TKS Assistant' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
"Registered 'TKS Assistant' for $account."
