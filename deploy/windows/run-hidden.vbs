' Runs run.ps1 with no window: a scheduled task that starts PowerShell directly shows a console on the desktop.
Set shell = CreateObject("WScript.Shell")
here = CreateObject("Scripting.FileSystemObject").GetParentFolderName(WScript.ScriptFullName)
shell.Run "powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File """ & here & "\run.ps1""", 0, False
