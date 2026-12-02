using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("GitHub SNI Bypass 托盘")]
[assembly: System.Reflection.AssemblyProduct("GitHub SNI Bypass")]
[assembly: System.Reflection.AssemblyCompany("Delete&")]
[assembly: System.Reflection.AssemblyVersion("1.1.6.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.1.6.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.1.6")]

namespace GsnibTray
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (Mutex m = new Mutex(true, @"Global\GitHubSNI-Bypass-Tray", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayContext());
            }
        }
    }

    class TrayContext : ApplicationContext
    {
        readonly string _dir;
        readonly string _exe;
        readonly string _list;
        readonly string _log;
        readonly string _cfg;
        const long LogMax = 2 * 1024 * 1024;
        const string DefaultArgs = "-f 1+s -k 1+s -n -e 1 --auto";
        DateTime _cfgStamp = DateTime.MinValue;
        DateTime _lastNetCheck = DateTime.MinValue;
        int _netFails = 0;
        int _healing = 0;
        System.Threading.SynchronizationContext _ui;

        NotifyIcon _icon;
        ToolStripMenuItem _head, _toggle, _autostart;
        Process _proc;
        bool _userStopped = false;
        int _fails = 0;
        DateTime _lastStart = DateTime.MinValue;
        readonly System.Windows.Forms.Timer _timer;

        public TrayContext()
        {
            _dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            _exe = Path.Combine(_dir, "goodbyedpi.exe");
            _list = Path.Combine(_dir, "github-hosts.txt");
            _log = Path.Combine(_dir, "运行日志.txt");
            _cfg = Path.Combine(_dir, "参数.txt");

            _icon = new NotifyIcon();
            _icon.Visible = true;
            _icon.DoubleClick += delegate { OpenLog(); };

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Font = new Font("Microsoft YaHei UI", 9F);

            _head = new ToolStripMenuItem("GitHub SNI Bypass");
            _head.Enabled = false;
            menu.Items.Add(_head);
            menu.Items.Add(new ToolStripSeparator());

            _toggle = new ToolStripMenuItem("停止分片");
            _toggle.Click += delegate { if (Running) StopCore(true); else { _userStopped = false; _fails = 0; StartCore(); } };
            menu.Items.Add(_toggle);

            ToolStripMenuItem restart = new ToolStripMenuItem("立即重启");
            restart.Click += delegate { StopCore(false); Thread.Sleep(300); StartCore(); };
            menu.Items.Add(restart);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem openLog = new ToolStripMenuItem("查看运行日志");
            openLog.Click += delegate { OpenLog(); };
            menu.Items.Add(openLog);

            ToolStripMenuItem openDir = new ToolStripMenuItem("打开安装目录");
            openDir.Click += delegate { Process.Start("explorer.exe", "\"" + _dir + "\""); };
            menu.Items.Add(openDir);

            ToolStripMenuItem editList = new ToolStripMenuItem("编辑域名清单");
            editList.Click += delegate
            {
                try { Process.Start("notepad.exe", "\"" + _list + "\""); }
                catch (Exception ex) { MessageBox.Show(ex.Message); }
            };
            menu.Items.Add(editList);

            ToolStripMenuItem editCfg = new ToolStripMenuItem("编辑启动参数");
            editCfg.Click += delegate
            {
                try
                {
                    if (!File.Exists(_cfg))
                        File.WriteAllText(_cfg, DefaultArgs + Environment.NewLine, System.Text.Encoding.UTF8);
                    Process.Start("notepad.exe", "\"" + _cfg + "\"");
                }
                catch (Exception ex) { MessageBox.Show(ex.Message); }
            };
            menu.Items.Add(editCfg);

            _autostart = new ToolStripMenuItem("开机自启");
            _autostart.CheckOnClick = false;
            _autostart.Click += delegate
            {
                bool on = !IsAutostartOn();
                SetAutostart(on);
                _autostart.Checked = on;
                Balloon(on ? "已加入开机自启" : "已取消开机自启");
            };
            menu.Items.Add(_autostart);

            ToolStripMenuItem heal = new ToolStripMenuItem("重新选路（重钉 hosts）");
            heal.Click += delegate
            {
                if (Interlocked.CompareExchange(ref _healing, 1, 0) != 0) return;
                Thread t = new Thread(delegate()
                {
                    try { HealHosts(); }
                    catch (Exception ex) { Log("重新选路失败：" + ex.Message); }
                    finally { Interlocked.Exchange(ref _healing, 0); }
                });
                t.IsBackground = true;
                t.Start();
            };
            menu.Items.Add(heal);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem uninstall = new ToolStripMenuItem("卸载");
            uninstall.Click += delegate { Uninstall(); };
            menu.Items.Add(uninstall);

            ToolStripMenuItem quit = new ToolStripMenuItem("退出");
            quit.Click += delegate
            {
                if (MessageBox.Show("退出后分片会停止，直到下次开机。确定退出？", "GitHub SNI Bypass",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                _userStopped = true;
                StopCore(true);
                _icon.Visible = false;
                ExitThread();
            };
            menu.Items.Add(quit);

            _icon.ContextMenuStrip = menu;

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 3000;
            _timer.Tick += delegate { Supervise(); };
            _timer.Start();

            StartCore();
        }

        bool Running
        {
            get { return _proc != null && !_proc.HasExited; }
        }

        string ArgsText()
        {
            try
            {
                if (File.Exists(_cfg))
                {
                    string s = File.ReadAllText(_cfg, System.Text.Encoding.UTF8).Trim();
                    if (s.Length > 0 && !s.StartsWith("#")) return s;
                }
            }
            catch { }
            return DefaultArgs;
        }

        void StartCore()
        {
            if (Running) return;
            if (!File.Exists(_exe)) { SetState(false, "主程序缺失"); return; }

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(_exe,
                    ArgsText() + " --blacklist \"" + _list + "\"");
                psi.WorkingDirectory = _dir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;

                _proc = new Process();
                _proc.StartInfo = psi;
                _proc.EnableRaisingEvents = true;
                _proc.Exited += delegate { _proc = null; };
                _proc.Start();
                _lastStart = DateTime.Now;

                Log("启动分片（PID " + _proc.Id + "）：" + psi.Arguments);
                try { _cfgStamp = File.Exists(_cfg) ? File.GetLastWriteTime(_cfg) : DateTime.MinValue; } catch { }
                SetState(true, "运行中");
            }
            catch (Exception ex)
            {
                Log("启动失败：" + ex.Message);
                SetState(false, "启动失败");
            }
        }

        void StopCore(bool logIt)
        {
            if (_proc != null)
            {
                try
                {
                    if (!_proc.HasExited)
                    {
                        _proc.Kill();
                        _proc.WaitForExit(3000);
                    }
                }
                catch { }
                _proc = null;
            }
            if (logIt) Log("已停止");
            SetState(false, "已停止");
        }

        void Supervise()
        {
            if (_ui == null) _ui = System.Threading.SynchronizationContext.Current;
            if (_userStopped) return;

            // 日志超限就轮转：即使程序没在写日志，外部写入也不会把文件撑爆
            try
            {
                if (File.Exists(_log) && new FileInfo(_log).Length > LogMax)
                {
                    string old = Path.Combine(_dir, "运行日志.old.txt");
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(_log, old);
                }
            }
            catch { }

            // 参数.txt 改过就自动重启，免去手动操作
            try
            {
                if (File.Exists(_cfg))
                {
                    DateTime t = File.GetLastWriteTime(_cfg);
                    if (_cfgStamp != DateTime.MinValue && t != _cfgStamp)
                    {
                        _cfgStamp = t;
                        Log("检测到参数变更，按新参数重启");
                        StopCore(false);
                        StartCore();
                        return;
                    }
                }
            }
            catch { }

            if (Running) { _fails = 0; ScheduleNetCheck(); return; }

            // 秒退视为环境问题，逐步退避，避免刷日志
            double alive = (DateTime.Now - _lastStart).TotalSeconds;
            if (alive < 5) _fails++;
            int wait = _fails >= 5 ? 30 : (_fails >= 2 ? 8 : 3);
            if (alive < wait) return;

            Log("检测到未运行，自动重启（连续失败 " + _fails + " 次）");
            StartCore();
        }

        // 每 15 分钟探一次主站：整条线路劣化（节点被限速、DNS 被重新污染）时，
        // 进程还活着但实际已经不通，只能靠实探发现，再自动重钉 hosts。
        void ScheduleNetCheck()
        {
            if (DateTime.Now - _lastNetCheck < TimeSpan.FromMinutes(15)) return;
            if (Interlocked.CompareExchange(ref _healing, 1, 0) != 0) return;
            _lastNetCheck = DateTime.Now;
            Thread t = new Thread(delegate()
            {
                try
                {
                    if (ProbeGithub())
                    {
                        _netFails = 0;
                    }
                    else
                    {
                        _netFails++;
                        Log("连通性探测失败（连续 " + _netFails + " 次）");
                        if (_netFails >= 2 && !_userStopped)
                        {
                            _netFails = 0;
                            HealHosts();
                        }
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref _healing, 0); }
            });
            t.IsBackground = true;
            t.Start();
        }

        bool ProbeGithub()
        {
            try
            {
                // .NET 4.0 默认只协商 TLS1.0，GitHub 已拒绝，不显式打开 TLS1.2 会误判为断线
                try { System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)3072; }
                catch { }
                System.Net.HttpWebRequest req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("https://github.com/");
                req.Method = "GET";
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
                req.UserAgent = "GitHubSNI-Bypass";
                req.AllowAutoRedirect = false;
                using (System.Net.HttpWebResponse resp = (System.Net.HttpWebResponse)req.GetResponse())
                    return (int)resp.StatusCode < 500;
            }
            catch { return false; }
        }

        void HealHosts()
        {
            string ps = Path.Combine(_dir, "install.ps1");
            if (!File.Exists(ps)) return;
            Log("连接劣化，重新选路并改写 hosts");
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -File \"" + ps + "\" -OnlyHosts");
                psi.WorkingDirectory = _dir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(240000)) { try { p.Kill(); } catch { } Log("重钉 hosts 超时"); return; }
                    if (p.ExitCode != 0) { Log("重钉 hosts 失败，退出码 " + p.ExitCode); return; }
                }
            }
            catch (Exception ex) { Log("重钉 hosts 异常：" + ex.Message); return; }

            Log("hosts 已更新，重启分片使新解析生效");
            // 停启与气泡都回到 UI 线程做，避免跨线程动托盘对象
            if (_ui != null)
            {
                _ui.Post(delegate
                {
                    StopCore(false);
                    StartCore();
                    Balloon("线路已自动优化");
                }, null);
            }
            else
            {
                StopCore(false);
                StartCore();
            }
        }

        void SetState(bool running, string text)
        {
            if (_icon == null) return;
            _icon.Icon = MakeIcon(running ? Color.FromArgb(34, 160, 90) : Color.FromArgb(140, 140, 140));
            string tip = "GitHub SNI Bypass · " + text;
            _icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            _head.Text = "GitHub SNI Bypass · " + text;
            _toggle.Text = running ? "停止分片" : "启动分片";
            _autostart.Checked = IsAutostartOn();
        }

        void Balloon(string text)
        {
            try
            {
                _icon.BalloonTipTitle = "GitHub SNI Bypass";
                _icon.BalloonTipText = text;
                _icon.ShowBalloonTip(2000);
            }
            catch { }
        }

        void OpenLog()
        {
            if (!File.Exists(_log)) File.WriteAllText(_log, "", System.Text.Encoding.UTF8);
            try { Process.Start("notepad.exe", "\"" + _log + "\""); } catch { }
        }

        void Log(string text)
        {
            try
            {
                if (File.Exists(_log) && new FileInfo(_log).Length > LogMax)
                {
                    string old = Path.Combine(_dir, "运行日志.old.txt");
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(_log, old);
                }
                File.AppendAllText(_log,
                    string.Format("[{0}] {1}{2}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), text, Environment.NewLine),
                    System.Text.Encoding.UTF8);
            }
            catch { }
        }

        static Icon MakeIcon(Color bg)
        {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using (SolidBrush b = new SolidBrush(bg))
                    g.FillEllipse(b, 1, 1, 30, 30);
                using (Font f = new Font("Segoe UI", 15F, FontStyle.Bold, GraphicsUnit.Pixel))
                using (SolidBrush w = new SolidBrush(Color.White))
                {
                    StringFormat sf = new StringFormat();
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString("G", f, w, new RectangleF(1, 1, 30, 30), sf);
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        bool IsAutostartOn()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe",
                    "/Query /TN \"GitHubSNI-Bypass\" /FO LIST");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    if (o.IndexOf("Disabled", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                    if (o.IndexOf("已禁用", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                    return o.IndexOf("GitHubSNI-Bypass", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        void SetAutostart(bool on)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe",
                    "/Change /TN \"GitHubSNI-Bypass\" " + (on ? "/ENABLE" : "/DISABLE"));
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi)) p.WaitForExit(8000);
            }
            catch { }
        }

        void Uninstall()
        {
            if (MessageBox.Show("确定卸载 GitHub SNI Bypass？\n将停止分片、还原 hosts、删除安装目录。",
                    "卸载确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            _userStopped = true;
            StopCore(false);
            _icon.Visible = false;

            string un = Path.Combine(_dir, "Uninstall.exe");
            try
            {
                if (File.Exists(un))
                    Process.Start(new ProcessStartInfo(un, "/uninstall /s") { UseShellExecute = true });
                else
                {
                    Process.Start(new ProcessStartInfo("powershell.exe",
                        "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(_dir, "uninstall.ps1") + "\"")
                    { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                }
            }
            catch { }
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { StopCore(false); } catch { }
                if (_icon != null) { _icon.Visible = false; _icon.Dispose(); }
                if (_timer != null) _timer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

