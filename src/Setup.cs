using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("GitHub SNI Bypass 安装程序")]
[assembly: AssemblyProduct("GitHub SNI Bypass")]
[assembly: AssemblyDescription("GitHub 域名 TLS 分片，仅作用于 GitHub 443")]
[assembly: AssemblyCompany("Delete&")]
[assembly: AssemblyVersion("1.3.6.0")]
[assembly: AssemblyFileVersion("1.3.6.0")]
[assembly: AssemblyInformationalVersion("1.3.6")]

namespace GsnibSetup
{
    static class Program
    {
        public const string Target = @"D:\实用软件\GitHubSNI-Bypass";
        public const string TaskName = "GitHubSNI-Bypass";
        public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\GitHubSNI-Bypass";
        public const string ShortcutName = "GitHub SNI Bypass 界面.lnk";
        public const string UiUrl = "http://127.0.0.1:18083/";

        [STAThread]
        static void Main(string[] args)
        {
            bool silentUninstall = false;
            bool silentInstall = false;
            bool quiet = false;
            foreach (string a in args)
            {
                if (a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) silentUninstall = true;
                if (a.Equals("/s", StringComparison.OrdinalIgnoreCase)) { quiet = true; silentUninstall = true; }
                if (a.Equals("/install", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("/i", StringComparison.OrdinalIgnoreCase)) { silentInstall = true; quiet = true; }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (silentInstall)
            {
                string logFile = Path.Combine(Path.GetTempPath(), "gsnib-install.log");
                StringBuilder sb = new StringBuilder();
                string r = Core.Install(delegate(string s)
                {
                    sb.AppendLine(s);
                    try { File.WriteAllText(logFile, sb.ToString(), new UTF8Encoding(true)); } catch { }
                });
                Environment.ExitCode = (r != null && r.StartsWith("OK")) ? 0 : 1;
                return;
            }

            if (silentUninstall)
            {
                if (!quiet && MessageBox.Show("确定卸载 GitHub SNI Bypass？\n将停止后台服务、还原 hosts、删除安装目录。",
                        "卸载确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;
                Core.Uninstall(null);
                return;
            }

            Application.Run(new MainForm());
        }
    }

    static class Core
    {
        public static string PayloadPath = Path.Combine(Path.GetTempPath(), "gsnib-payload-" + Guid.NewGuid().ToString("N") + ".zip");

        public static void Log(Action<string> sink, string text)
        {
            if (sink != null) sink(text);
        }

        public static void ExtractPayload(Action<string> log)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            {
                if (s == null) throw new Exception("安装包内缺少 payload.zip，安装程序已损坏");
                using (FileStream fs = File.Create(PayloadPath)) s.CopyTo(fs);
            }
            Directory.CreateDirectory(Program.Target);
            using (ZipArchive z = ZipFile.OpenRead(PayloadPath))
            {
                foreach (ZipArchiveEntry e in z.Entries)
                {
                    string dest = Path.Combine(Program.Target, e.FullName.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    for (int i = 0; ; i++)
                    {
                        try { e.ExtractToFile(dest, true); break; }
                        catch (IOException)
                        {
                            if (i >= 5) throw;
                            Log(log, "文件被占用，重试：" + e.FullName);
                            Thread.Sleep(800);
                        }
                    }
                }
                Log(log, string.Format("解出 {0} 个文件到 {1}", z.Entries.Count, Program.Target));
            }

            // 升级时清掉旧版本遗留的组件
            foreach (string stale in new string[] { "daemon.ps1", "标准输出.log", "错误输出.log" })
            {
                string f = Path.Combine(Program.Target, stale);
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
            File.Delete(PayloadPath);
        }

        public static void StopExisting()
        {
            Run("schtasks.exe", "/End /TN \"" + Program.TaskName + "\"");
            foreach (string name in new string[] { "GitHubSNI-Tray", "goodbyedpi" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
            }

            // 驱动会锁住 WinDivert64.sys，覆盖前必须先停掉本模块自己的服务
            // 只处理路径落在安装目录内的那一个，不动其它软件自带的 WinDivert
            string script =
                "Get-CimInstance Win32_SystemDriver -EA 0 | " +
                "Where-Object { $_.Name -like 'WinDivert*' -and $_.PathName -like '*GitHubSNI-Bypass*' } | " +
                "ForEach-Object { sc.exe stop $_.Name | Out-Null }; " +
                "Start-Sleep -Milliseconds 800; " +
                "Get-CimInstance Win32_SystemDriver -EA 0 | " +
                "Where-Object { $_.Name -like 'WinDivert*' -and $_.PathName -like '*GitHubSNI-Bypass*' } | " +
                "ForEach-Object { sc.exe delete $_.Name | Out-Null };";
            RunPowerShellInline(script, null);
            Thread.Sleep(1200);
        }

        public static int Run(string file, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(file, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (Process p = Process.Start(psi))
            {
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return -1; }
                return p.ExitCode;
            }
        }

        public static int RunPowerShell(string script, Action<string> log)
        {
            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = Program.Target;

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object o, DataReceivedEventArgs e)
                { if (e.Data != null) Log(log, e.Data); };
                p.ErrorDataReceived += delegate(object o, DataReceivedEventArgs e)
                { if (e.Data != null && e.Data.Trim().Length > 0) Log(log, "[错误] " + e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static string Install(Action<string> log)
        {
            try
            {
                Log(log, "停止已有实例…");
                StopExisting();

                Log(log, "释放内置文件（含 WinDivert 驱动）…");
                ExtractPayload(log);

                string self = Assembly.GetExecutingAssembly().Location;
                string copy = Path.Combine(Program.Target, "Uninstall.exe");
                if (!string.Equals(self, copy, StringComparison.OrdinalIgnoreCase))
                    File.Copy(self, copy, true);

                Log(log, "执行安装脚本…");
                int code = RunPowerShell(Path.Combine(Program.Target, "install.ps1"), log);
                Log(log, "安装脚本退出码：" + code);

                WriteUninstallEntry();
                CreateDesktopShortcut(log);

                string resultFile = Path.Combine(Program.Target, "安装结果.txt");
                string result = File.Exists(resultFile) ? File.ReadAllText(resultFile, Encoding.UTF8).Trim() : "";
                Log(log, "自检结果：" + result);
                return result;
            }
            catch (Exception ex)
            {
                Log(log, "异常：" + ex.ToString());
                return "FAIL: " + ex.Message;
            }
        }

        public static void WriteUninstallEntry()
        {
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Program.UninstallKey))
            {
                string self = Path.Combine(Program.Target, "Uninstall.exe");
                k.SetValue("DisplayName", "GitHub SNI Bypass");
                k.SetValue("DisplayVersion", "1.3.6");
                k.SetValue("Publisher", "Delete&");
                k.SetValue("InstallLocation", Program.Target);
                k.SetValue("DisplayIcon", Path.Combine(Program.Target, "app.ico"));
                k.SetValue("UninstallString", "\"" + self + "\" /uninstall");
                k.SetValue("QuietUninstallString", "\"" + self + "\" /uninstall /s");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", 300, RegistryValueKind.DWord);
            }
        }

        public static void RemoveUninstallEntry()
        {
            Registry.LocalMachine.DeleteSubKeyTree(Program.UninstallKey, false);
        }

        // 桌面快捷方式：直指本机界面，图标用安装目录里的 app.ico
        public static void CreateDesktopShortcut(Action<string> log)
        {
            try
            {
                string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    Program.ShortcutName);
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                    new object[] { lnk });
                Type scType = sc.GetType();
                // 目标必须写真实 exe + --ui：WScript 的 TargetPath 不接受 http:// 地址，
                // 存成 URL 会得到一个“双击没反应”的空壳快捷方式
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc,
                    new object[] { Path.Combine(Program.Target, "GitHubSNI-Tray.exe") });
                scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { "--ui" });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc,
                    new object[] { Program.Target });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc,
                    new object[] { Path.Combine(Program.Target, "app.ico") });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, sc,
                    new object[] { "GitHub SNI Bypass 控制界面（默认浏览器打开）" });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                Log(log, "已创建桌面快捷方式：" + lnk);
            }
            catch (Exception ex) { Log(log, "创建桌面快捷方式失败：" + ex.Message); }
        }

        public static void RemoveDesktopShortcut()
        {
            try
            {
                string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    Program.ShortcutName);
                if (File.Exists(lnk)) File.Delete(lnk);
            }
            catch { }
        }

        public static bool IsInstalled()
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Program.UninstallKey))
                return k != null;
        }

        public static void Uninstall(Action<string> log)
        {
            try { StopExisting(); } catch { }
            RemoveDesktopShortcut();

            string ps = Path.Combine(Program.Target, "uninstall.ps1");
            if (File.Exists(ps))
            {
                Log(log, "执行卸载脚本…");
                RunPowerShell(ps, log);
            }

            RemoveUninstallEntry();

            // 残留兜底：hosts 段、计划任务、驱动服务
            string fallback =
                "$h=Join-Path $env:SystemRoot 'System32\\drivers\\etc\\hosts';" +
                "$t=(Get-Content -LiteralPath $h -Encoding UTF8) -join \"`n\";" +
                "$b='# >>> GitHubSNI-Bypass begin >>>';$e='# <<< GitHubSNI-Bypass end <<<';" +
                "$t=[regex]::Replace($t,\"(?s)\\r?\\n?\"+[regex]::Escape($b)+\".*?\"+[regex]::Escape($e),'');" +
                "Set-Content -LiteralPath $h -Value ($t.TrimEnd()+\"`n\") -Encoding UTF8;" +
                "schtasks /Delete /TN '" + Program.TaskName + "' /F 2>$null;" +
                "Get-CimInstance Win32_SystemDriver -EA 0 | Where-Object { $_.Name -like 'WinDivert*' -and $_.PathName -like '*GitHubSNI-Bypass*' } | ForEach-Object { sc.exe stop $_.Name | Out-Null; Start-Sleep -Milliseconds 400; sc.exe delete $_.Name | Out-Null };";
            RunPowerShellInline(fallback, null);

            try
            {
                if (Directory.Exists(Program.Target))
                {
                    foreach (string f in Directory.GetFiles(Program.Target)) { try { File.Delete(f); } catch { } }
                    foreach (string d in Directory.GetDirectories(Program.Target)) { try { Directory.Delete(d, true); } catch { } }
                }
            }
            catch { }

            string self = Assembly.GetExecutingAssembly().Location;
            string root = Path.GetDirectoryName(self);
            bool inTarget = string.Equals(root.TrimEnd('\\'), Program.Target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            if (inTarget)
            {
                // 必须把 cmd 工作目录切走，否则 rmdir 删不掉“当前目录”；每次重试间隔 1 秒等自身句柄释放
                string args = "/c cd /d \"%TEMP%\" & ping 127.0.0.1 -n 3 >nul & "
                    + "for /l %i in (1,1,25) do @(rmdir /s /q \"" + Program.Target + "\" 2>nul & "
                    + "if exist \"" + Program.Target + "\" (ping 127.0.0.1 -n 2 >nul) else exit)";
                Process.Start(new ProcessStartInfo("cmd.exe", args)
                {
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetTempPath()
                });
            }
            else
            {
                try { Directory.Delete(Program.Target, true); } catch { }
            }

            Log(log, "卸载完成");
            if (log == null)
                MessageBox.Show("已卸载：后台服务、hosts 段、驱动服务、安装目录均已清理。",
                    "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        public static void RunPowerShellInline(string command, Action<string> log)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "gsnib-fallback-" + Guid.NewGuid().ToString("N") + ".ps1");
            File.WriteAllText(tmp, command, new UTF8Encoding(true));
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -File \"" + tmp + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    p.WaitForExit(30000);
                }
            }
            finally { try { File.Delete(tmp); } catch { } }
        }
    }

    class MainForm : Form
    {
        readonly TextBox _log = new TextBox();
        readonly Button _btnInstall = new Button();
        readonly Button _btnUninstall = new Button();
        readonly Label _status = new Label();

        public MainForm()
        {
            Text = "GitHub SNI Bypass 安装程序";
            ClientSize = new Size(620, 470);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = Color.White;

            Label title = new Label();
            title.Text = "GitHub SNI Bypass";
            title.Font = new Font("Microsoft YaHei UI", 16F, FontStyle.Bold);
            title.SetBounds(24, 18, 400, 34);
            Controls.Add(title);

            Label sub = new Label();
            sub.Text = "只对 GitHub 域名做 TLS 分片，不设代理、不装证书。驱动已内置。";
            sub.ForeColor = Color.FromArgb(90, 90, 90);
            sub.SetBounds(26, 54, 560, 20);
            Controls.Add(sub);

            Label pathLabel = new Label();
            pathLabel.Text = "安装位置：" + Program.Target;
            pathLabel.SetBounds(26, 84, 560, 20);
            Controls.Add(pathLabel);

            _status.SetBounds(26, 110, 560, 20);
            _status.ForeColor = Color.FromArgb(0, 120, 60);
            Controls.Add(_status);

            _btnInstall.Text = "安装";
            _btnInstall.SetBounds(26, 136, 96, 32);
            _btnInstall.Click += OnInstall;
            Controls.Add(_btnInstall);

            _btnUninstall.Text = "卸载";
            _btnUninstall.SetBounds(132, 136, 96, 32);
            _btnUninstall.Click += OnUninstall;
            Controls.Add(_btnUninstall);

            Button close = new Button();
            close.Text = "关闭";
            close.SetBounds(238, 136, 96, 32);
            close.Click += delegate { Close(); };
            Controls.Add(close);

            _log.Multiline = true;
            _log.ReadOnly = true;
            _log.ScrollBars = ScrollBars.Vertical;
            _log.BackColor = Color.FromArgb(248, 248, 248);
            _log.Font = new Font("Consolas", 9F);
            _log.SetBounds(26, 180, 568, 266);
            Controls.Add(_log);

            RefreshState();
        }

        void RefreshState()
        {
            bool installed = Core.IsInstalled();
            _status.Text = installed ? "状态：已安装（可重复安装以修复）" : "状态：未安装";
            _btnUninstall.Enabled = installed;
        }

        void Append(string s)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(Append), s);
                return;
            }
            _log.AppendText(s + Environment.NewLine);
        }

        void Busy(bool busy)
        {
            _btnInstall.Enabled = !busy;
            _btnUninstall.Enabled = !busy && Core.IsInstalled();
            if (busy) _status.Text = "正在处理…";
        }

        void OnInstall(object sender, EventArgs e)
        {
            Busy(true);
            _log.Clear();
            Thread t = new Thread(delegate()
            {
                string result = Core.Install(Append);
                bool ok = result != null && result.StartsWith("OK");
                string message = ok ? "安装成功" : ("安装未通过自检：" + result);

                BeginInvoke(new Action(delegate()
                {
                    Busy(false);
                    RefreshState();
                    _status.Text = message;
                    _status.ForeColor = ok ? Color.FromArgb(0, 120, 60) : Color.FromArgb(180, 40, 40);
                    Append(message);
                    MessageBox.Show(message, "GitHub SNI Bypass",
                        MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                }));
            });
            t.IsBackground = true;
            t.Start();
        }

        void OnUninstall(object sender, EventArgs e)
        {
            if (MessageBox.Show("确定卸载？将停止后台服务、还原 hosts、删除安装目录。", "卸载确认",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            Busy(true);
            _log.Clear();
            Thread t = new Thread(delegate()
            {
                Core.Uninstall(Append);
                BeginInvoke(new Action(delegate()
                {
                    Busy(false);
                    RefreshState();
                    _status.Text = "已卸载";
                    _status.ForeColor = Color.FromArgb(0, 120, 60);
                }));
            });
            t.IsBackground = true;
            t.Start();
        }
    }
}

