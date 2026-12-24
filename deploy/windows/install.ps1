# Readies this folder to be started from the desktop: the scheduled task "TKS Assistant", which runs run.ps1 with no window
# in the signed-in session of the account running this, never elevated and only when asked (it has no trigger), and the
# desktop shortcuts: "TKS Assistant", which opens assistant.ps1's menu, and "TKS Talk", which turns talking on and off.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
# The account as Windows names it (MACHINE\user): over ssh, USERDOMAIN reads WORKGROUP, which names no account.
$account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
if (-not (Test-Path (Join-Path $root 'settings.env'))) { Copy-Item (Join-Path $root 'settings.env.example') (Join-Path $root 'settings.env') }

$action = New-ScheduledTaskAction -Execute 'wscript.exe' -Argument ('"{0}"' -f (Join-Path $root 'run-hidden.vbs')) -WorkingDirectory $root
$principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
# Registered afresh: registering over a task keeps the triggers it had.
Unregister-ScheduledTask -TaskName 'TKS Assistant' -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask -TaskName 'TKS Assistant' -Action $action -Principal $principal -Settings $settings -Force | Out-Null

function Add-Shortcut([string] $name, [string] $command, [string] $description) {
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path ([Environment]::GetFolderPath('Desktop')) "$name.lnk"))
    $shortcut.TargetPath = Join-Path $PSHOME 'powershell.exe'
    $shortcut.Arguments = ('-NoProfile -ExecutionPolicy Bypass -File "{0}" {1}' -f (Join-Path $root 'assistant.ps1'), $command).Trim()
    $shortcut.WorkingDirectory = $root
    $shortcut.Description = $description
    $shortcut.Save()
}
Add-Shortcut 'TKS Assistant' '' 'Start and stop the assistant on this computer'
Add-Shortcut 'TKS Talk' 'talk' 'Talk to the assistant, and stop talking to it'
"Registered 'TKS Assistant' for $account, started only when asked, and put its shortcuts on the desktop."
