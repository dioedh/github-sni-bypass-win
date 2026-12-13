using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

static class TrayApp
{
    static string root;
    static string service;
    static NotifyIcon icon;
    static ToolStripMenuItem miStatus, miAuto;
    static bool busy;

    static bool IsAdmin()
    {
        try
        {
            var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    static void Main()
    {
        // 普通权限启动时先尝试提权重开；用户拒绝 UAC 则继续以普通权限运行，
        // 菜单里的启动/停止会再走一次 runas，避免“点了没反应”。
        if (!IsAdmin())
        {
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath)
                {
                    UseShellExecute = true,
                    Verb = "runas"
                });
                return;
            }
            catch { }
        }

        bool created;
        using (var mutex = new Mutex(true, "Global\\GitHubSNI-Bypass-Tray", out created))
        {
            if (!created) return;
            root = Path.GetDirectoryName(Path.GetDirectoryName(Application.ExecutablePath));
            service = Path.Combine(root, "scripts\\service.ps1");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var menu = new ContextMenuStrip();
            miStatus = new ToolStripMenuItem("状态：读取中…");
            miStatus.Enabled = false;
            menu.Items.Add(miStatus);
            menu.Items.Add(new ToolStripSeparator());

            var miStart = new ToolStripMenuItem("启动加速");
            var miStop = new ToolStripMenuItem("停止加速");
            var miOpen = new ToolStripMenuItem("打开目录");
            miAuto = new ToolStripMenuItem("开机自动启动加速");
            miAuto.CheckOnClick = true;
            var miExit = new ToolStripMenuItem("退出（不再自愈）");
            menu.Items.Add(miStart);
            menu.Items.Add(miStop);
            menu.Items.Add(miAuto);
            menu.Items.Add(miOpen);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miExit);

            icon = new NotifyIcon();
            try { icon.Icon = new Icon(Path.Combine(root, "tray", "octocat.ico")); }
            catch { icon.Icon = SystemIcons.Shield; }
            icon.Text = "GitHub SNI Bypass";
            icon.ContextMenuStrip = menu;
            icon.Visible = true;

            miStart.Click += delegate { RunService("start"); };
            miStop.Click += delegate { RunService("stop"); };
            miOpen.Click += delegate { Process.Start("explorer.exe", root); };
            miAuto.Click += delegate { SetAuto(miAuto.Checked); };
            miExit.Click += delegate
            {
                RunService("stop");
                icon.Visible = false;
                Application.Exit();
            };

            var timer = new System.Windows.Forms.Timer();
            timer.Interval = 8000;
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            Refresh();

            Application.Run();
        }
    }

    static bool PortOpen(int port)
    {
        try
        {
            using (var c = new TcpClient())
            {
                var ar = c.BeginConnect("127.0.0.1", port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(600)) return false;
                c.EndConnect(ar);
                return true;
            }
        }
        catch { return false; }
    }

    static void Refresh()
    {
        if (busy) return;
        var running = PortOpen(443) && Process.GetProcessesByName("ghrp").Length > 0;
        var s = running ? "运行中" : "已停止";
        miStatus.Text = "状态：" + s;
        icon.Text = "GitHub SNI Bypass — " + s;
        miAuto.Checked = AutoEnabled();
    }

    static bool AutoEnabled()
    {
        var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/Query /TN \"GitHubSNI-Bypass-Win-Start\"")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        p.WaitForExit(3000);
        return p.ExitCode == 0;
    }

    static void SetAuto(bool on)
    {
        var boot = Path.Combine(root, "tray\\boot.ps1");
        var args = on
            ? "/Create /TN \"GitHubSNI-Bypass-Win-Start\" /TR \"powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \\\"" + boot + "\\\"\" /SC ONLOGON /RL HIGHEST /F"
            : "/Delete /TN \"GitHubSNI-Bypass-Win-Start\" /F";
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args);
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            if (IsAdmin()) { psi.CreateNoWindow = true; psi.UseShellExecute = false; }
            else { psi.UseShellExecute = true; psi.Verb = "runas"; }
            var ps = Process.Start(psi);
            if (ps != null) ps.WaitForExit(5000);
        }
        catch
        {
            icon.ShowBalloonTip(3000, "需要管理员权限", "已取消授权，开机自启未修改。", ToolTipIcon.Warning);
        }
        Refresh();
    }

    static void RunService(string action)
    {
        if (busy) return;
        busy = true;
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -File \"" + service + "\" " + action);
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            if (IsAdmin())
            {
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
            }
            else
            {
                psi.UseShellExecute = true;
                psi.Verb = "runas";
            }
            var p = Process.Start(psi);
            if (p != null) p.WaitForExit(12000);
        }
        catch
        {
            icon.ShowBalloonTip(3000, "需要管理员权限", "已取消授权，服务未" + (action == "start" ? "启动" : "停止") + "。", ToolTipIcon.Warning);
        }
        finally { busy = false; Refresh(); }
    }
}
