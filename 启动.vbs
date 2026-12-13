Set sh = CreateObject("Shell.Application")
Set ws = CreateObject("WScript.Shell")
Set fso = CreateObject("Scripting.FileSystemObject")
d = fso.GetParentFolderName(WScript.ScriptFullName)
ps = d & "\scripts\service.ps1"
tray = d & "\tray\GitHubSNI-Tray.exe"

' 优先走已注册的登录任务：任务以最高权限运行，启动服务+托盘且不弹 UAC
rc = ws.Run("schtasks.exe /Query /TN ""GitHubSNI-Bypass-Win-Start""", 0, True)
If rc = 0 Then
  ws.Run "schtasks.exe /Run /TN ""GitHubSNI-Bypass-Win-Start""", 0, False
Else
  sh.ShellExecute "powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File """ & ps & """ start", "", "runas", 0
  If fso.FileExists(tray) Then sh.ShellExecute tray, "", d, "runas", 0
End If
