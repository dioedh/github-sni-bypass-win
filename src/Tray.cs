using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("GitHub SNI Bypass 托盘")]
[assembly: System.Reflection.AssemblyProduct("GitHub SNI Bypass")]
[assembly: System.Reflection.AssemblyCompany("Delete&")]
[assembly: System.Reflection.AssemblyVersion("1.3.6.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.3.6.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.3.6")]

namespace GsnibTray
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool wantUi = false;
            foreach (string a in args)
                if (a.Equals("--ui", StringComparison.OrdinalIgnoreCase)) wantUi = true;

            bool created;
            using (Mutex m = new Mutex(true, @"Global\GitHubSNI-Bypass-Tray", out created))
            {
                if (!created)
                {
                    // 桌面快捷方式走这里：已经在跑，直接把已有界面打开
                    if (wantUi) OpenRunningUi();
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayContext(wantUi));
            }
        }

        // 探活已有实例的界面端口（18083-18094），找到就交给默认浏览器
        static void OpenRunningUi()
        {
            for (int p = 18083; p <= 18094; p++)
            {
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + p + "/api/status");
                    req.Timeout = 1200;
                    req.ReadWriteTimeout = 1200;
                    using (WebResponse resp = req.GetResponse())
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string body = sr.ReadToEnd();
                        if (body.Contains("\"ver\""))
                        {
                            Process.Start("http://127.0.0.1:" + p + "/");
                            return;
                        }
                    }
                }
                catch { }
            }
            MessageBox.Show("后台服务未在运行，请先在开始菜单或任务计划里启动 GitHub SNI Bypass。",
                "GitHub SNI Bypass", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
        const string RepoUrl = "https://github.com/dioedh/github-sni-bypass-win";
        DateTime _cfgStamp = DateTime.MinValue;
        DateTime _lastNetCheck = DateTime.MinValue;
        DateTime _lastHeal = DateTime.MinValue;
        DateTime _lastForceHeal = DateTime.MinValue;
        DateTime _lastPromoFix = DateTime.MinValue;
        DateTime _lastHostsCheck = DateTime.MinValue;
        int _netFails = 0;
        int _healing = 0;
        System.Threading.SynchronizationContext _ui;

        NotifyIcon _icon;
        Icon _appIcon;
        ToolStripMenuItem _head, _toggle, _autostart;
        Process _proc;
        bool _userStopped = false;
        int _fails = 0;
        DateTime _lastStart = DateTime.MinValue;
        readonly System.Windows.Forms.Timer _timer;
        readonly object _coreLock = new object();

        // 浏览器界面：本机 127.0.0.1 回环监听，端口从 18083 起找空闲的
        int _port = 0;
        HttpListener _http;

        public TrayContext(bool openUiOnStart = false)
        {
            _dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            _exe = Path.Combine(_dir, "goodbyedpi.exe");
            // 手动/登录启动即视为恢复，清掉上次“退出”留下的停止标记
            try { string _sf = Path.Combine(_dir, "stop.flag"); if (File.Exists(_sf)) File.Delete(_sf); } catch { }
            _list = Path.Combine(_dir, "github-hosts.txt");
            _log = Path.Combine(_dir, "运行日志.txt");
            _cfg = Path.Combine(_dir, "参数.txt");

            _icon = new NotifyIcon();
            _appIcon = TryLoadIcon();
            if (_appIcon != null) _icon.Icon = _appIcon;
            _icon.Visible = true;
            _icon.DoubleClick += delegate { OpenUi(); };

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Font = new Font("Microsoft YaHei UI", 9F);

            _head = new ToolStripMenuItem("GitHub SNI Bypass");
            _head.Enabled = false;
            menu.Items.Add(_head);

            ToolStripMenuItem openUi = new ToolStripMenuItem("打开界面");
            openUi.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            openUi.Click += delegate { OpenUi(); };
            menu.Items.Add(openUi);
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
                    try { HealHosts(true, true); }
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
                try { File.WriteAllText(Path.Combine(_dir, "stop.flag"), DateTime.Now.ToString("s")); } catch { }
                StopCore(true);
                StopUi();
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
            StartUi();
            ResetTrayPromotion();
            if (openUiOnStart)
            {
                // 快捷方式冷启动：等界面服务绑上端口再开浏览器
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 300;
                t.Tick += delegate { t.Stop(); t.Dispose(); OpenUi(); };
                t.Start();
            }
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
                    if (s.Length > 0 && !s.StartsWith("#"))
                    {
                        // 只认以 '-' 开头的参数行，防止误改（如写成 abc）把引擎参数搞坏导致 raw/gist 全断
                        if (s.StartsWith("-")) return s;
                        Log("参数文件内容无效（应以 - 开头），本次改用默认参数：" + s);
                    }
                }
            }
            catch { }
            return DefaultArgs;
        }

        void StartCore()
        {
            lock (_coreLock)
            {
                if (Running) return;
                if (!File.Exists(_exe)) { SetState(false, "主程序缺失"); return; }
                // 上次异常退出可能留下孤儿分片，先清掉本目录的，避免两个引擎同时改包
                try
                {
                    foreach (Process q in Process.GetProcessesByName("goodbyedpi"))
                    {
                        try
                        {
                            if (string.Equals(q.MainModule.FileName, _exe, StringComparison.OrdinalIgnoreCase))
                            {
                                int qid = q.Id; q.Kill(); q.WaitForExit(3000);
                                Log("清理孤儿分片（PID " + qid + "）");
                            }
                        }
                        catch { }
                    }
                }
                catch { }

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
        }

        void StopCore(bool logIt)
        {
            lock (_coreLock)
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
        }

        void Supervise()
        {
            if (_ui == null) _ui = System.Threading.SynchronizationContext.Current;
            if (_userStopped) return;

            // hosts 固定段可能被安全软件清掉，定期核对：缺了就补，否则界面显示“运行中”其实已经没有保护
            CheckHostsBlock();

            // 低频把托盘注册项的“常显”标记按回隐藏（每 5 分钟最多一次）
            if (DateTime.Now - _lastPromoFix > TimeSpan.FromMinutes(5))
            {
                _lastPromoFix = DateTime.Now;
                ResetTrayPromotion();
            }

            // 日志超限就轮转：即使程序没在写日志，外部写入也不会把文件撑爆
            try
            {
                if (File.Exists(_log) && new FileInfo(_log).Length > LogMax)
                {
                    string old = Path.Combine(_dir, "运行日志.old.txt");
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(_log, old);
                    // 立即重建空日志：否则轮转后到下次写日志之间，日志文件是消失的
                    File.WriteAllText(_log, "");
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

        // 每 60 秒探一次：钉住的单条边缘一失效，成功率立刻归零，必须一分钟内换掉
        void ScheduleNetCheck()
        {
            if (DateTime.Now - _lastNetCheck < TimeSpan.FromMinutes(1)) return;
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
                        // 单次抖动不重钉：一分钟一次的探测连错两次（约 2 分钟）才算边缘失效，
                        // 否则线路抖一下就把正在用的连接切了，反而更卡
                        if (_netFails >= 2 && !_userStopped)
                        {
                            _netFails = 0;
                            // 先分清是“钉错边缘”还是“整条线路在黑洞”：TCP 都连不上时重钉毫无用处，
                            // 只会白白重启分片、把用户正在用的连接切断（实测抖动窗口内各 IP 会同时掉）
                            if (LineIsDown())
                            {
                                Log("线路整体不通（TCP 都连不上），本次不重钉，等待恢复");
                            }
                            // 强制重钉跳过 1 小时限频；冷却 10 分钟，避免抖动期反复重启
                            else if (DateTime.Now - _lastForceHeal >= TimeSpan.FromMinutes(10))
                            {
                                _lastForceHeal = DateTime.Now;
                                HealHosts(true);
                            }
                        }
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref _healing, 0); }
            });
            t.IsBackground = true;
            t.Start();
        }

        // 用 curl 实探：.NET 栈受 TLS 版本、系统代理设置影响，曾误报断线并触发无效重钉
        // 跑一次 curl（单进程多 URL），返回每行 -w 的输出；句柄全部显式释放
        string RunCurl(string args, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("curl.exe", args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string o;
                    using (StreamReader so = p.StandardOutput) o = so.ReadToEnd();
                    using (StreamReader se = p.StandardError) se.ReadToEnd();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } }
                    return o;
                }
            }
            catch { return ""; }
        }

        // 健康探测必须用 curl：.NET 栈在本网络下会对 github.com 随机 7 秒超时（实测 2 次里 1 次），
        // 用它做判据会在线路正常时误判断线，触发无意义的重钉和重启分片
        // raw.githubusercontent.com 这条线在本网络多数边缘被整段封锁（实测 4 个边缘 3 个 0/3），
        // 它挂了换 IP 也救不回来，所以只把主站和 API 作为硬性判据
        bool ProbeGithub()
        {
            string args = "-s -o NUL -o NUL -o NUL --max-time 8 -w \"%{http_code}\\n\" "
                + "https://github.com/ https://api.github.com/meta "
                + "https://raw.githubusercontent.com/github/gitignore/main/README.md";
            string o = RunCurl(args, 32000);
            int idx = 0;
            bool mainOk = false, apiOk = false;
            foreach (string ln in o.Split('\n'))
            {
                string code = ln.Trim();
                if (code.Length != 3) continue;
                int n;
                if (!int.TryParse(code, out n)) { idx++; continue; }
                // 4xx 说明服务器已在应答（403/429 多半是限流），不能当成断线
                bool ok = n >= 200 && n < 500;
                if (idx == 0) mainOk = ok;
                else if (idx == 1) apiOk = ok;
                idx++;
            }
            return mainOk && apiOk;
        }

        // 用 TCP 握手区分“线路整体黑洞”和“单个边缘失效”：几个已知可用边缘都连不上，
        // 说明是整条线路在丢 SYN，这时候换 IP 没有意义
        bool LineIsDown()
        {
            string[] ips = new string[] { "20.247.166.64", "20.27.177.113", "140.82.112.3" };
            foreach (string ip in ips)
            {
                try
                {
                    using (System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient())
                    {
                        IAsyncResult ar = c.BeginConnect(ip, 443, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(1500) && c.Connected) return false;
                    }
                }
                catch { }
            }
            return true;
        }

        void CheckHostsBlock()
        {
            if (DateTime.Now - _lastHostsCheck < TimeSpan.FromMinutes(1)) return;
            _lastHostsCheck = DateTime.Now;
            try
            {
                int n = CountHostsBlock();
                string hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
                if (!File.Exists(hosts)) return;
                string body = File.ReadAllText(hosts);
                bool ok = body.Contains("# >>> GitHubSNI-Bypass begin >>>") && body.Contains("# <<< GitHubSNI-Bypass end <<<");
                if (!ok || n < 30)
                {
                    Log("hosts 固定段缺失或不完整（条目 " + n + "），自动重钉");
                    HealHosts(true);
                }
            }
            catch { }
        }

        int CountHostsBlock()
        {
            try
            {
                string hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
                if (!File.Exists(hosts)) return 0;
                string body = File.ReadAllText(hosts);
                int b = body.IndexOf("# >>> GitHubSNI-Bypass begin >>>");
                int e = body.IndexOf("# <<< GitHubSNI-Bypass end <<<");
                if (b < 0 || e < 0) return 0;
                string seg = body.Substring(b, e - b);
                int n = 0;
                foreach (string ln in seg.Split('\n'))
                    if (ln.Length > 0 && char.IsDigit(ln[0])) n++;
                return n;
            }
            catch { return 0; }
        }

        // 读出本模块的 hosts 固定段（含 IP 行），用于判断重钉是否真的换了边缘
        string ReadHostsBlock()
        {
            try
            {
                string hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"drivers\etc\hosts");
                if (!File.Exists(hosts)) return "";
                string body = File.ReadAllText(hosts);
                int b = body.IndexOf("# >>> GitHubSNI-Bypass begin >>>");
                int e = body.IndexOf("# <<< GitHubSNI-Bypass end <<<");
                if (b < 0 || e < 0 || e < b) return "";
                return body.Substring(b, e - b);
            }
            catch { return ""; }
        }

        // Windows 一旦把这个托盘图标提为常显，会把 IsPromoted 记成 1 并长期保留；
        // 这里在启动时和低频巡检时把它按回 0，保证图标留在隐藏区（不改其它程序的项）
        void ResetTrayPromotion()
        {
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings"))
                {
                    if (root == null) return;
                    string exe = Path.Combine(_dir, "GitHubSNI-Tray.exe");
                    foreach (string name in root.GetSubKeyNames())
                    {
                        using (RegistryKey k = root.OpenSubKey(name, true))
                        {
                            if (k == null) continue;
                            object p = k.GetValue("ExecutablePath");
                            if (p == null) continue;
                            if (!string.Equals(p.ToString(), exe, StringComparison.OrdinalIgnoreCase)) continue;
                            object v = k.GetValue("IsPromoted");
                            if (v != null && v.ToString() == "0") continue;
                            k.SetValue("IsPromoted", 0, RegistryValueKind.DWord);
                            Log("托盘图标被提升为常显，已复位到隐藏区");
                        }
                    }
                }
            }
            catch { }
        }

        int CountDomains()
        {
            try
            {
                if (!File.Exists(_list)) return 0;
                int n = 0;
                foreach (string ln in File.ReadAllLines(_list))
                {
                    string s = ln.Trim();
                    if (s.Length == 0 || s.StartsWith("#")) continue;
                    n++;
                }
                return n;
            }
            catch { return 0; }
        }

        void HealHosts(bool force = false, bool notify = false)
        {
            string ps = Path.Combine(_dir, "install.ps1");
            if (!File.Exists(ps)) return;
            // 限频：一小时最多重钉一次，避免网络抖动时反复改写 hosts
            if (!force && DateTime.Now - _lastHeal < TimeSpan.FromHours(1))
            {
                Log("距上次重钉不足 1 小时，本次跳过");
                return;
            }
            string before = ReadHostsBlock();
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
                    string err;
                    using (StreamReader se = p.StandardError) err = se.ReadToEnd();
                    using (StreamReader so = p.StandardOutput) so.ReadToEnd();
                    if (!p.WaitForExit(240000)) { try { p.Kill(); } catch { } Log("重钉 hosts 超时"); return; }
                    if (p.ExitCode != 0)
                    {
                        err = (err ?? "").Trim();
                        if (err.Length > 400) err = err.Substring(err.Length - 400);
                        Log("重钉 hosts 失败，退出码 " + p.ExitCode + (err.Length > 0 ? "：" + err.Replace("\r", " ").Replace("\n", " ") : ""));
                        return;
                    }
                }
            }
            catch (Exception ex) { Log("重钉 hosts 异常：" + ex.Message); return; }

            try
            {
                string hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"drivers\etc\hosts");
                string body = File.ReadAllText(hosts);
                if (!body.Contains("# >>> GitHubSNI-Bypass begin >>>"))
                {
                    Log("重钉后 hosts 段缺失，放弃重启并保留原状");
                    return;
                }
            }
            catch { }

            _lastHeal = DateTime.Now;

            // 重钉常常选回同一批边缘 IP：内容没变就没必要重启分片，重启只会白切用户正在用的连接
            string after = ReadHostsBlock();
            if (before.Length > 0 && string.Equals(before, after, StringComparison.Ordinal))
            {
                Log("hosts 段内容未变（未换到新 IP），跳过重启分片");
                return;
            }

            Log("hosts 已更新，重启分片使新解析生效");
            // 停启与气泡都回到 UI 线程做，避免跨线程动托盘对象
            if (_ui != null)
            {
                _ui.Post(delegate
                {
                    StopCore(false);
                    StartCore();
                    // 自动重钉不弹气泡：一弹通知 Windows 就会把这个托盘图标顶到任务栏常显
                    if (notify) Balloon("线路已自动优化");
                }, null);
            }
            else
            {
                StopCore(false);
                StartCore();
                if (notify) Balloon("线路已自动优化");
            }
        }

        Icon TryLoadIcon()
        {
            try
            {
                string f = Path.Combine(_dir, "app.ico");
                if (File.Exists(f)) return new Icon(f);
            }
            catch { }
            return null;
        }

        Icon _curIcon;

        void SetState(bool running, string text)
        {
            if (_icon == null) return;
            try
            {
                if (_appIcon != null)
                {
                    _icon.Icon = _appIcon;
                }
                else
                {
                    Icon old = _curIcon;
                    _curIcon = MakeIcon(running ? Color.FromArgb(34, 160, 90) : Color.FromArgb(140, 140, 140));
                    _icon.Icon = _curIcon;
                    if (old != null) old.Dispose();
                }
            }
            catch { }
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
                // 弹过通知后 Windows 会把这个图标顶到任务栏常显，3 秒后按回隐藏区
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 3000;
                t.Tick += delegate { t.Stop(); t.Dispose(); ResetTrayPromotion(); };
                t.Start();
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
            Icon copy = null;
            try
            {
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
                IntPtr h = bmp.GetHicon();
                try
                {
                    using (Icon tmp = Icon.FromHandle(h)) copy = (Icon)tmp.Clone();
                }
                finally { DestroyIcon(h); }
            }
            catch { }
            finally { bmp.Dispose(); }
            return copy;
        }

        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr hIcon);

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
                    string o;
                    using (StreamReader so = p.StandardOutput) o = so.ReadToEnd();
                    using (StreamReader se = p.StandardError) se.ReadToEnd();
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
            StopUi();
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

        // ---------------- 浏览器界面 ----------------

        void StartUi()
        {
            for (int p = 18083; p < 18095; p++)
            {
                HttpListener l = null;
                try
                {
                    l = new HttpListener();
                    l.Prefixes.Add("http://127.0.0.1:" + p + "/");
                    l.Start();
                    _http = l;
                    _port = p;
                    break;
                }
                catch
                {
                    try { if (l != null) l.Close(); } catch { }
                }
            }
            if (_http == null) { Log("界面服务启动失败：18083-18094 端口都被占用"); return; }

            Thread t = new Thread(delegate()
            {
                while (true)
                {
                    HttpListenerContext ctx;
                    try { ctx = _http.GetContext(); }
                    catch { break; }
                    ThreadPool.QueueUserWorkItem(delegate(object st) { Handle((HttpListenerContext)st); }, ctx);
                }
            });
            t.IsBackground = true;
            t.Start();
            Log("界面已就绪：http://127.0.0.1:" + _port + "/");
        }

        void StopUi()
        {
            try { if (_http != null) { _http.Stop(); _http.Close(); } } catch { }
            _http = null;
        }

        void OpenUi()
        {
            if (_http == null)
            {
                StartUi();
                if (_http == null) { MessageBox.Show("界面服务没能启动，端口 18083-18094 都被占用。", "GitHub SNI Bypass"); return; }
            }
            try { Process.Start(new ProcessStartInfo("http://127.0.0.1:" + _port + "/") { UseShellExecute = true }); }
            catch { }
        }

        void Handle(HttpListenerContext ctx)
        {
            try
            {
                string path = (ctx.Request.Url == null) ? "/" : ctx.Request.Url.AbsolutePath;
                if (path == "/" || path == "/index.html") Send(ctx, 200, "text/html; charset=utf-8", UiHtml());
                else if (path == "/api/status") Send(ctx, 200, "application/json; charset=utf-8", StatusJson());
                else if (path == "/api/probe") Send(ctx, 200, "application/json; charset=utf-8", ProbeJson());
                else if (path == "/api/log") Send(ctx, 200, "text/plain; charset=utf-8", TailLog(14));
                else if (path == "/api/act") Send(ctx, 200, "application/json; charset=utf-8", Act(ctx.Request.QueryString["do"]));
                else if (path == "/favicon.ico") { try { ctx.Response.StatusCode = 204; ctx.Response.Close(); } catch { } }
                else Send(ctx, 404, "text/plain; charset=utf-8", "not found");
            }
            catch (Exception ex)
            {
                try { Send(ctx, 500, "text/plain; charset=utf-8", "err: " + ex.Message); } catch { }
            }
            finally
            {
                try { ctx.Response.Close(); } catch { }
            }
        }

        static void Send(HttpListenerContext ctx, int code, string type, string body)
        {
            byte[] buf = Encoding.UTF8.GetBytes(body ?? "");
            try
            {
                ctx.Response.StatusCode = code;
                ctx.Response.ContentType = type;
                ctx.Response.ContentLength64 = buf.Length;
                // 必须关掉输出流并 Close：不关的话连接句柄要等 GC 才回收，
                // 页面每 8 秒轮询一次就会看着像“只涨不落”的泄漏
                using (Stream os = ctx.Response.OutputStream) os.Write(buf, 0, buf.Length);
            }
            finally { try { ctx.Response.Close(); } catch { } }
        }

        string UiHtml()
        {
            try
            {
                string f = Path.Combine(_dir, "ui.html");
                if (File.Exists(f)) return File.ReadAllText(f, Encoding.UTF8);
            }
            catch { }
            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>GitHub SNI Bypass</title></head>"
                 + "<body style=\"background:#0d1117;color:#e6edf3;font-family:system-ui;padding:24px\">"
                 + "<h3>界面文件缺失</h3><p>安装目录下没有 ui.html，请重新安装。</p></body></html>";
        }

        string StatusJson()
        {
            bool run = Running;
            int engine = 0;
            try { if (run) engine = _proc.Id; } catch { }
            string ver = "1.3.2";
            try { ver = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).FileVersion; } catch { }
            int hosts = CountHostsBlock();
            int domains = CountDomains();
            string args = ArgsText().Replace("\\", "\\\\").Replace("\"", "\\\"");
            if (args.Length > 120) args = args.Substring(0, 120);
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"ver\":\"").Append(ver)
              .Append("\",\"tray\":").Append(Process.GetCurrentProcess().Id)
              .Append(",\"running\":").Append(run ? "true" : "false")
              .Append(",\"engine\":").Append(engine)
              .Append(",\"hosts\":").Append(hosts)
              .Append(",\"domains\":").Append(domains)
              .Append(",\"autostart\":").Append(IsAutostartOn() ? "true" : "false")
              .Append(",\"port\":").Append(_port)
              .Append(",\"args\":\"").Append(args).Append("\"}");
            return sb.ToString();
        }

        // UI 探测：单进程 curl 依次打四个域名（不再起线程/子进程风暴），
        // 每行输出 http_code|time_total，顺序对应下面的 hosts
        string ProbeJson()
        {
            string[] hosts = new string[] { "github.com", "api.github.com", "raw.githubusercontent.com", "codeload.github.com" };
            StringBuilder a = new StringBuilder("-s --max-time 7");
            for (int i = 0; i < hosts.Length; i++) a.Append(" -o NUL");
            a.Append(" -w \"%{http_code}|%{time_total}\\n\"");
            for (int i = 0; i < hosts.Length; i++) a.Append(" https://").Append(hosts[i]).Append("/");
            string o = RunCurl(a.ToString(), 35000);
            string[] lines = o.Split('\n');

            StringBuilder sb = new StringBuilder("[");
            for (int i = 0; i < hosts.Length; i++)
            {
                string code = "000";
                double sec = 0;
                if (i < lines.Length)
                {
                    string[] p = lines[i].Trim().Split('|');
                    if (p.Length >= 1 && p[0].Trim().Length == 3) code = p[0].Trim();
                    if (p.Length >= 2)
                    {
                        double d;
                        if (double.TryParse(p[1], System.Globalization.NumberStyles.Any,
                                System.Globalization.CultureInfo.InvariantCulture, out d)) sec = d;
                    }
                }
                if (i > 0) sb.Append(",");
                sb.Append("{\"host\":\"").Append(hosts[i]).Append("\",\"code\":\"").Append(code)
                  .Append("\",\"t\":").Append(sec.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
                  .Append("}");
            }
            sb.Append("]");
            return sb.ToString();
        }

        string TailLog(int n)
        {
            try
            {
                if (!File.Exists(_log)) return "（暂无日志）";
                string[] all = File.ReadAllLines(_log, Encoding.UTF8);
                int start = Math.Max(0, all.Length - n);
                StringBuilder sb = new StringBuilder();
                for (int i = start; i < all.Length; i++) sb.AppendLine(all[i]);
                return sb.ToString();
            }
            catch (Exception ex) { return "日志读取失败：" + ex.Message; }
        }

        string Act(string d)
        {
            if (String.IsNullOrEmpty(d)) return "{\"ok\":false,\"msg\":\"缺少动作\"}";
            try
            {
                if (d == "start")
                {
                    _userStopped = false; _fails = 0; StartCore();
                    return "{\"ok\":true,\"msg\":\"已启动分片\"}";
                }
                if (d == "stop")
                {
                    _userStopped = true; StopCore(true);
                    return "{\"ok\":true,\"msg\":\"已停止分片\"}";
                }
                if (d == "restart")
                {
                    StopCore(false); Thread.Sleep(300); StartCore();
                    return "{\"ok\":true,\"msg\":\"已重启分片\"}";
                }
                // 重新跑一遍装机包：托盘本身以高权限常驻，由它拉起的安装程序能写 hosts / HKLM，
                // 不需要人为点 UAC（用于验证“装完自动建桌面快捷方式”这条路径）
                if (d == "install")
                {
                    string exe = Path.Combine(_dir, "Uninstall.exe");
                    if (!File.Exists(exe)) return "{\"ok\":false,\"msg\":\"装机包缺失\"}";
                    try
                    {
                        Process.Start(new ProcessStartInfo(exe, "/install /i")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            WorkingDirectory = _dir
                        });
                        return "{\"ok\":true,\"msg\":\"已开始重新安装，约 2-4 分钟后看状态\"}";
                    }
                    catch (Exception ex) { return "{\"ok\":false,\"msg\":\"启动装机包失败：" + ex.Message + "\"}"; }
                }
                if (d == "repin")
                {
                    if (Interlocked.CompareExchange(ref _healing, 1, 0) != 0)
                        return "{\"ok\":false,\"msg\":\"已有一次选路在进行\"}";
                    _lastNetCheck = DateTime.MinValue;
                    Thread t = new Thread(delegate()
                    {
                        // 手动点的重新选路必须真的执行：以前走 force=false 会被“1 小时限频”挡掉，
                        // 界面上点了却毫无反应（日志只剩“距上次重钉不足 1 小时，本次跳过”）
                        try { HealHosts(true, true); }
                        catch (Exception ex) { Log("重新选路失败：" + ex.Message); }
                        finally { Interlocked.Exchange(ref _healing, 0); }
                    });
                    t.IsBackground = true;
                    t.Start();
                    return "{\"ok\":true,\"msg\":\"已开始重新选路，约 1-2 分钟后看状态\"}";
                }
                if (d == "log") { OpenLog(); return "{\"ok\":true,\"msg\":\"已打开日志\"}"; }
                if (d == "dir") { Process.Start("explorer.exe", "\"" + _dir + "\""); return "{\"ok\":true,\"msg\":\"已打开安装目录\"}"; }
                if (d == "ui") { OpenUi(); return "{\"ok\":true,\"msg\":\"已打开界面\"}"; }
                return "{\"ok\":false,\"msg\":\"未知动作\"}";
            }
            catch (Exception ex) { return "{\"ok\":false,\"msg\":\"" + ex.Message.Replace("\"", "'") + "\"}"; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { StopCore(false); } catch { }
                try { StopUi(); } catch { }
                if (_icon != null) { _icon.Visible = false; _icon.Dispose(); }
                if (_timer != null) _timer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
