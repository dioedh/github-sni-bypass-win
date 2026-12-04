' GitHubSNI-Bypass watchdog launcher
' Runs watchdog.ps1 with no console window (wscript is a GUI-subsystem host,
' so Windows never creates a console for it; powershell is launched hidden).
Option Explicit
Dim fso, sh, dir, cmd
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh = CreateObject("WScript.Shell")
dir = fso.GetParentFolderName(WScript.ScriptFullName)
cmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & dir & "\watchdog.ps1"""
sh.Run cmd, 0, False
