using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Queqiao;
using QueqiaoA;

namespace QTest
{
    // A 端测试：规则/hosts 纯逻辑、界面缩放截图、本机 sshd + 真实隧道集成
    internal static class TestA
    {
        internal static string OpenSsh;     // 测试用 OpenSSH 目录（含 sshd.exe）
        internal static string ShotDir;     // 截图输出目录
        internal static string RealKnownHosts;
        private static Process server;
        private static TcpListener echo;
        private const int SshPort = 2222;
        private const int EchoPort = 18443;

        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            OpenSsh = args.Length > 0 ? args[0] : null;
            ShotDir = args.Length > 1 ? args[1] : Path.GetTempPath();
            string root = Path.Combine(Path.GetTempPath(), "qq_test_run_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            T.Init(root);
            string realProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            RealKnownHosts = Path.Combine(realProfile, ".ssh", "known_hosts");
            byte[] khBefore = File.Exists(RealKnownHosts) ? File.ReadAllBytes(RealKnownHosts) : null;

            try
            {
                Application.EnableVisualStyles();
                // 界面线程上的异常默认会弹出模态框（表现为卡死），这里改为记录成失败
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    T.Check("界面线程未处理异常: " + e.Exception.Message, false, e.Exception.ToString());
                };
                T.Section("规则校验 RuleTable");
                Rules();
                T.Section("hosts 文本变换 HostsFile");
                Hosts();
                T.Section("界面：100% 缩放");
                Ui(96f, "a_100.png");
                T.Section("界面：模拟 150% 缩放");
                Ui(64f, "a_150.png");
                if (OpenSsh == null || !File.Exists(Path.Combine(OpenSsh, "sshd.exe")))
                    Console.WriteLine("  (未提供 OpenSSH 目录，跳过集成测试)");
                else
                {
                    T.Section("集成：本机 sshd + 真实隧道");
                    Integration();
                }
            }
            catch (Exception ex)
            {
                T.Check("未处理异常: " + ex.Message, false, ex.ToString());
            }
            finally
            {
                StopServer();
                KillSsh();
            }

            // 安全网：主机指纹应记录在程序目录，真实的 ~/.ssh/known_hosts 不能被改动；万一改了就还原并判失败
            byte[] khAfter = File.Exists(RealKnownHosts) ? File.ReadAllBytes(RealKnownHosts) : null;
            bool same = (khBefore == null && khAfter == null)
                || (khBefore != null && khAfter != null && Convert.ToBase64String(khBefore) == Convert.ToBase64String(khAfter));
            T.Section("收尾");
            T.Check("真实的 known_hosts 没有被测试改动", same, RealKnownHosts);
            if (!same)
            {
                if (khBefore == null) File.Delete(RealKnownHosts);
                else File.WriteAllBytes(RealKnownHosts, khBefore);
            }
            T.Check("没有残留 ssh.exe", SshProcs().Count == 0, SshProcs().Count + " 个");
            try { Directory.Delete(root, true); } catch { }
            return T.Finish();
        }

        // ---------- 进程管理 ----------

        // 当前用户名下的全部 ssh.exe（测试机器上平时没有 ssh 在跑）
        internal static List<int> SshProcs()
        {
            List<int> pids = new List<int>();
            using (ManagementObjectSearcher s = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Process WHERE Name='ssh.exe'"))
            using (ManagementObjectCollection rows = s.Get())
                foreach (ManagementObject r in rows) pids.Add(Convert.ToInt32(r["ProcessId"]));
            return pids;
        }

        internal static void KillSsh()
        {
            foreach (int pid in SshProcs())
            {
                try { Process p = Process.GetProcessById(pid); if (!p.HasExited) p.Kill(); }
                catch { }
            }
        }

        internal static void StopServer()
        {
            if (echo != null) { try { echo.Stop(); } catch { } echo = null; }
            if (server != null)
            {
                try { if (!server.HasExited) server.Kill(); } catch { }
                server = null;
            }
        }

        // 用测试目录里的 sshd.exe 起一个只监听 127.0.0.1:2222 的服务端
        internal static string StartServer(string hostKey, string authorizedKeys)
        {
            StopServer();
            string cfg = Path.Combine(T.Root, "sshd_config");
            File.WriteAllText(cfg, "Port " + SshPort + "\nListenAddress 127.0.0.1\nHostKey " + hostKey
                + "\nAuthorizedKeysFile " + authorizedKeys + "\nPubkeyAuthentication yes\nPasswordAuthentication no\nAllowTcpForwarding yes\n");
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(OpenSsh, "sshd.exe"), "-f \"" + cfg + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            server = new Process();
            server.StartInfo = psi;
            server.Start();
            bool up = T.PumpUntil(delegate { return SshdListening(); }, 8000);
            if (!up)
            {
                string err = server.StandardError.ReadToEnd();
                throw new Exception("测试 sshd 没能监听 " + SshPort + "：" + err);
            }
            return cfg;
        }

        private static bool SshdListening()
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect("127.0.0.1", SshPort, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(300)) return false;
                    c.EndConnect(ar);
                }
                return true;
            }
            catch { return false; }
        }

        // 隧道另一头的"目标服务"：收到什么就原样回什么
        internal static void StartEcho()
        {
            echo = new TcpListener(System.Net.IPAddress.Parse("127.0.0.1"), EchoPort);
            echo.Start();
            Thread t = new Thread(new ThreadStart(delegate
            {
                while (echo != null)
                {
                    TcpClient c;
                    try { c = echo.AcceptTcpClient(); }
                    catch { return; }
                    try
                    {
                        using (c)
                        using (NetworkStream s = c.GetStream())
                        {
                            byte[] buf = new byte[256];
                            int n = s.Read(buf, 0, buf.Length);
                            if (n > 0) s.Write(buf, 0, n);
                        }
                    }
                    catch { }
                }
            }));
            t.IsBackground = true;
            t.Start();
        }

        // 经隧道发一个词并期待原样收到；失败返回 null
        internal static string EchoThrough(string ip, int port, string text)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    c.ReceiveTimeout = 5000;
                    c.Connect(ip, port);
                    NetworkStream s = c.GetStream();
                    byte[] b = Encoding.UTF8.GetBytes(text);
                    s.Write(b, 0, b.Length);
                    byte[] buf = new byte[256];
                    int n = s.Read(buf, 0, buf.Length);
                    return Encoding.UTF8.GetString(buf, 0, n);
                }
            }
            catch { return null; }
        }

        internal static MainForm NewForm()
        {
            T.Messages.Clear();
            MainForm f = new MainForm();
            // 不显示出来的窗体没有句柄，后台线程的日志和界面回调都会被丢弃，所以先隐身显示一次
            f.ShowInTaskbar = false;
            f.Opacity = 0;
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-20000, -20000);
            f.Show();
            Application.DoEvents();
            ((NotifyIcon)T.Get(f, "tray")).Visible = false;
            return f;
        }

        internal static bool Listening(MainForm f, string ip, int port)
        {
            return (bool)T.CallStatic(typeof(MainForm), "Listening", ip, port);
        }

        internal static string Status(MainForm f)
        {
            return ((Label)T.Get(f, "lblStatus")).Text;
        }

        // 状态栏的更新比 tunnelOn 晚一个界面消息：断言状态之前先把消息循环跑到它跟上为止
        internal static string WaitStatus(MainForm f, Func<string, bool> match)
        {
            T.PumpUntil(delegate { return match(Status(f)); }, 5000);
            return Status(f);
        }

        internal static string LogText(MainForm f)
        {
            return ((TextBox)T.Get(f, "txtLog")).Text;
        }

        private static int CountOf(string text, string part)
        {
            int n = 0;
            for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
            return n;
        }

        // 走真实的「启动鹊桥」入口：界面上的配置会被读取、校验并保存。
        // （不能直接调 StartWorker：停止标志 stopRequested 初始为 true，只有这个入口会把它复位）
        internal static bool Start(MainForm f, int timeoutMs)
        {
            ((TextBox)T.Get(f, "txtServer")).Text = AppCfg.Server;
            ((TextBox)T.Get(f, "txtPort")).Text = AppCfg.Port.ToString();
            ((TextBox)T.Get(f, "txtUser")).Text = AppCfg.User;
            ((TextBox)T.Get(f, "txtKey")).Text = AppCfg.KeyPath;
            T.Call(f, "RefreshGrid");
            T.Call(f, "StartTunnel");
            return T.PumpUntil(delegate { return (bool)T.Get(f, "tunnelOn"); }, timeoutMs);
        }

        internal static void CloseForm(MainForm f)
        {
            T.Set(f, "exiting", true);
            f.Close();
        }

        // ---------- 单元：规则校验 ----------

        private static bool Throws(Action a, string fragment)
        {
            try { a(); return false; }
            catch (Exception ex) { return ex.Message.Contains(fragment); }
        }

        private static void Rules()
        {
            Rule r = RuleTable.Parse(" API.DeepSeek.com ", "127.1", "443", "443");
            T.Check("域名规则规范化（小写、回环 IP 补全）",
                r.Host == "api.deepseek.com" && r.LocalIp == "127.0.0.1" && r.Mapping == "127.0.0.1 api.deepseek.com", r.Mapping);
            T.Check("域名大小写不影响 IsDomain", r.IsDomain);
            T.Check("IPv4 目标允许本地/远端端口不同", RuleTable.Parse("1.2.3.4", "127.0.0.2", "8443", "443").LocalPort == 8443);
            T.Check("域名规则本地端口≠远端端口 被拒绝",
                Throws(delegate { RuleTable.Parse("a.com", "127.0.0.2", "8443", "443"); }, "必须等于远端端口"));
            T.Check("回环 IP 写成内网地址 被拒绝",
                Throws(delegate { RuleTable.Parse("a.com", "10.10.10.2", "443", "443"); }, "127.x.x.x"));
            T.Check("回环 IP 写成 127.0.0.2 被接受", RuleTable.Parse("a.com", "127.0.0.2", "443", "443").LocalIp == "127.0.0.2");
            T.Check("带空格的域名 被拒绝", Throws(delegate { RuleTable.Parse("bad host", "127.0.0.2", "443", "443"); }, "域名格式无效"));
            T.Check("IPv6 目标 被拒绝", Throws(delegate { RuleTable.Parse("::1", "127.0.0.2", "443", "443"); }, "只支持域名或 IPv4"));
            T.Check("空目标 被拒绝", Throws(delegate { RuleTable.Parse("", "127.0.0.2", "443", "443"); }, "不能为空"));
            T.Check("端口越界 被拒绝", Throws(delegate { RuleTable.Parse("a.com", "127.0.0.2", "70000", "443"); }, "本地端口无效"));

            T.Check("空规则表 被拒绝", Throws(delegate { RuleTable.ValidateAll(new List<Rule>()); }, "至少需要一条"));
            List<Rule> dupListener = new List<Rule>();
            dupListener.Add(new Rule("a.com", "127.0.0.2", 443, 443));
            dupListener.Add(new Rule("b.com", "127.0.0.2", 443, 443));
            T.Check("同一 IP:端口给两个域名 被拒绝", Throws(delegate { RuleTable.ValidateAll(dupListener); }, "本地监听重复"));
            List<Rule> dupDomain = new List<Rule>();
            dupDomain.Add(new Rule("a.com", "127.0.0.2", 443, 443));
            dupDomain.Add(new Rule("a.com", "127.0.0.3", 443, 443));
            T.Check("同一域名出现两次 被拒绝", Throws(delegate { RuleTable.ValidateAll(dupDomain); }, "域名重复"));
            List<Rule> ok = new List<Rule>();
            ok.Add(new Rule("a.com", "127.0.0.2", 443, 443));
            ok.Add(new Rule("b.com", "127.0.0.2", 8443, 8443));
            RuleTable.ValidateAll(ok);
            T.Check("同一 IP 不同端口给不同域名 允许", true);
            T.Check("B 地址格式校验", Throws(delegate { RuleTable.ValidateEndpoint("10.10.10.1 x", 22, "Administrator"); }, "B 地址格式无效")
                && Throws(delegate { RuleTable.ValidateEndpoint("10.10.10.1", 22, "a@b"); }, "不能包含"));
        }

        // ---------- 单元：hosts 文本变换 ----------

        private const string SampleHosts =
            "# Copyright (c) 1993-2009 Microsoft Corp.\r\n#\r\n# 127.0.0.1       localhost\r\n# ::1             localhost\r\n10.0.0.5 intranet.portal";

        private static List<Rule> TwoRules()
        {
            List<Rule> l = new List<Rule>();
            l.Add(new Rule("api.deepseek.com", "127.0.0.2", 443, 443));
            l.Add(new Rule("zcode.z.ai", "127.0.0.3", 443, 443));
            return l;
        }

        private static void Hosts()
        {
            List<Rule> rules = TwoRules();
            string once = HostsFile.Sync(SampleHosts, rules);
            T.Check("原内容原样保留", once.StartsWith(SampleHosts));
            T.Check("文件末尾没有换行时先补一个空行再接管理块", once.Contains("intranet.portal\r\n\r\n" + HostsFile.Begin));
            T.Check("映射写入管理块", once.Contains(HostsFile.Begin + "\r\n127.0.0.2 api.deepseek.com\r\n127.0.0.3 zcode.z.ai\r\n" + HostsFile.End));
            T.Check("结果以换行结尾", once.EndsWith("\r\n"));
            T.Check("保留 CRLF 换行风格", !once.Replace("\r\n", "").Contains("\n"));
            T.Check("重复同步返回 null（幂等）", HostsFile.Sync(once, rules) == null);
            T.Check("HasMapping 不区分大小写", HostsFile.HasMapping(once, "127.0.0.2 API.DEEPSEEK.COM"));
            T.Check("HasMapping 不会被注释行骗过", !HostsFile.HasMapping("# 127.0.0.2 api.deepseek.com", "127.0.0.2 api.deepseek.com"));

            string lf = HostsFile.Sync("# hello\n1.1.1.1 a.b\n", rules);
            T.Check("LF 换行风格同样保留", !lf.Contains("\r") && lf.Contains("a.b\n\n" + HostsFile.Begin));

            // 规则改了回环 IP：旧映射不能留下
            List<Rule> changed = TwoRules();
            changed[0] = new Rule("api.deepseek.com", "127.0.0.9", 443, 443);
            string c2 = HostsFile.Sync(once, changed);
            T.Check("规则改 IP 后旧映射被替换", !c2.Contains("127.0.0.2 api.deepseek.com") && c2.Contains("127.0.0.9 api.deepseek.com"));

            // 旧版本写下的、没有标记的映射行：应当被收编进管理块而不是产生重复
            string legacy = SampleHosts + "\r\n127.0.0.2 api.deepseek.com\r\n127.0.0.3 zcode.z.ai\r\n";
            string adopted = HostsFile.Sync(legacy, rules);
            int count = 0, idx = 0;
            while ((idx = adopted.IndexOf("api.deepseek.com", idx)) >= 0) { count++; idx++; }
            T.Check("旧版本的无标记映射行被收编（不重复）", count == 1, count + " 处");

            // 删除
            string removed = HostsFile.Remove(once, rules);
            T.Check("删除管理块后回到原内容", removed == SampleHosts + "\r\n");
            T.Check("再次删除返回 null", HostsFile.Remove(removed, rules) == null);
            T.Check("删除时也带走旧版本的无标记映射行", HostsFile.Remove(legacy, rules) == SampleHosts + "\r\n");
            T.Check("纯 IPv4 规则不碰 hosts", HostsFile.Sync(SampleHosts, new List<Rule> { new Rule("1.2.3.4", "127.0.0.9", 443, 443) }) == null);

            // 结束标记丢失：只丢弃确定是鹊桥写的行，别人的内容要保住
            string broken = SampleHosts + "\r\n" + HostsFile.Begin + "\r\n127.0.0.2 api.deepseek.com\r\nMatch User someone\r\n    AllowTcpForwarding no\r\n";
            T.Check("结束标记丢失时保留用户内容", HostsFile.Remove(broken, rules).EndsWith("Match User someone\r\n    AllowTcpForwarding no\r\n"));
            // 结束标记丢失、后面紧跟别人写的回环映射：只跳过自己那两行，第三行必须留下
            string broken2 = SampleHosts + "\r\n" + HostsFile.Begin + "\r\n127.0.0.2 api.deepseek.com\r\n127.0.0.3 zcode.z.ai\r\n127.0.0.1 localhost\r\n";
            T.Check("结束标记丢失时不吞掉别人的回环映射", HostsFile.Remove(broken2, rules) == SampleHosts + "\r\n127.0.0.1 localhost\r\n");

            // 别人写的、指向其它地址的映射
            string foreign = once.Replace("10.0.0.5 intranet.portal", "10.0.0.5 intranet.portal\r\n1.2.3.4 api.deepseek.com # 运维加的\r\n5.6.7.8 zcode.z.ai");
            List<string> found = HostsFile.FindForeignMappings(foreign, rules);
            T.Check("发现 2 条外来映射", found.Count == 2 && found[0].StartsWith("第 6 行") && found[0].Contains("1.2.3.4 api.deepseek.com"), string.Join(" | ", found.ToArray()));
            T.Check("外来映射：IP 相同的不算", HostsFile.FindForeignMappings(once, rules).Count == 0);
            T.Check("外来映射：注释里的不算", HostsFile.FindForeignMappings(foreign.Replace("1.2.3.4 api.deepseek.com", "# 1.2.3.4 api.deepseek.com"), rules).Count == 1);
        }

        // ---------- 界面 ----------

        // 共享读：产品代码可能正在重写这个文件
        private static string ReadShared(string path)
        {
            for (int i = 0; i < 50; i++)
            {
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (StreamReader sr = new StreamReader(fs))
                        return sr.ReadToEnd();
                }
                catch (IOException) { Thread.Sleep(100); }
            }
            return null;
        }

        private static bool Near(double actual, double expected)
        {
            return Math.Abs(actual - expected) <= 2;
        }

        private static void Ui(float dpi, string png)
        {
            Qq.DesignDpi = dpi;
            MainForm f = null;
            try
            {
                f = NewForm();
                ((TextBox)T.Get(f, "txtKey")).Text = @"C:\Users\operator\.ssh\queqiao_link";
                double k = 96.0 / dpi;   // 期望的缩放倍数
                using (Bitmap bmp = T.Shot(f))
                {
                    Directory.CreateDirectory(ShotDir);
                    bmp.Save(Path.Combine(ShotDir, png), System.Drawing.Imaging.ImageFormat.Png);
                }
                DataGridView grid = (DataGridView)T.Get(f, "grid");
                TextBox log = (TextBox)T.Get(f, "txtLog");
                // 以客户端区域为准：边框在本机 96 DPI 下不会缩放
                Rectangle wa = Screen.FromControl(f).WorkingArea;
                bool tallerThanScreen = 808 * k > wa.Height;
                double expectW = 984 * k - (tallerThanScreen ? SystemInformation.VerticalScrollBarWidth : 0);
                T.Check("客户端宽度按比例缩放（有滚动条时扣除其宽度）", Near(f.ClientSize.Width, expectW), f.ClientSize.Width + "x" + f.ClientSize.Height);
                T.Check("规则表尺寸", Near(grid.Width, 936 * k) && Near(grid.Height, 232 * k), grid.Width + "x" + grid.Height);
                T.Check("AutoScrollMinSize 随缩放", Near(f.AutoScrollMinSize.Width, 984 * k) && Near(f.AutoScrollMinSize.Height, 769 * k),
                    f.AutoScrollMinSize.Width + "x" + f.AutoScrollMinSize.Height);
                if (tallerThanScreen)
                {
                    // 窗口比屏幕高：裁剪到工作区，并出现滚动条保证内容可达
                    T.Check("窗口比屏幕高时裁剪到工作区", f.Height == wa.Height, f.Height + " / " + wa.Height);
                    T.Check("裁剪后出现纵向滚动条", f.VerticalScroll.Visible);
                }
                else
                {
                    T.Check("客户端高度按比例缩放", Near(f.ClientSize.Height, 769 * k), f.ClientSize.Width + "x" + f.ClientSize.Height);
                    T.Check("没有多余滚动条", !f.HorizontalScroll.Visible && !f.VerticalScroll.Visible);
                }
                T.Check("日志框不越界", log.Bottom <= f.AutoScrollMinSize.Height && log.Right <= f.ClientSize.Width);

                // 规则表：改远端端口时，域名规则的本地端口应跟着变；IPv4 规则不变
                grid.Rows.Add("example.com", "127.0.0.9", "443", "443");
                grid.Rows.Add("9.9.9.9", "127.0.0.11", "8443", "443");
                grid.CurrentCell = grid.Rows[0].Cells[3];
                if (grid.BeginEdit(false))
                {
                    grid.Rows[0].Cells[3].Value = "8443";
                    grid.EndEdit();
                    T.Check("域名规则：本地端口跟随远端端口", Convert.ToString(grid.Rows[0].Cells[2].Value) == "8443",
                        "本地=" + grid.Rows[0].Cells[2].Value);
                }
                else
                {
                    Console.WriteLine("  (规则表无法进入编辑态，跳过端口联动检查)");
                }
                try
                {
                    T.Call(f, "GridToRules");
                    T.Check("第 2 行 IPv4 规则本地≠远端 允许通过校验", true);
                }
                catch (Exception ex)
                {
                    T.Check("GridToRules 不应报错: " + ex.Message, false);
                }

                // "停止后保持 hosts 映射" 勾选状态写进 ini
                CheckBox chk = (CheckBox)T.Get(f, "chkKeepHosts");
                chk.Checked = false;
                T.Check("取消勾选后 ini 写入 keephosts=0", AppCfg.KeepHosts == false && File.ReadAllText(AppCfg.IniPath).Contains("keephosts=0"));
                chk.Checked = true;
                T.Check("重新勾选后 ini 写入 keephosts=1", File.ReadAllText(AppCfg.IniPath).Contains("keephosts=1"));
            }
            finally
            {
                Qq.DesignDpi = 96f;
                if (f != null) CloseForm(f);
            }
        }

        // ---------- 集成：本机 sshd + 真实隧道 ----------

        private static void Keygen(string args)
        {
            Cmd.Result r = Cmd.Run(Path.Combine(OpenSsh, "ssh-keygen.exe"), args, 20000, Cmd.Utf8);
            if (!r.Ok) throw new Exception("ssh-keygen 失败: " + r.Output);
        }

        // icacls 输出里每个访问控制项一行，形如  BUILTIN\Administrators:(F)
        private static int AceCount(string path)
        {
            Cmd.Result r = Cmd.Run("icacls.exe", "\"" + path + "\"", 15000);
            int n = 0;
            foreach (string line in r.Output.Split('\n')) if (line.Contains(":(")) n++;
            return n;
        }

        private static bool SshAliveWith(string key)
        {
            using (ManagementObjectSearcher s = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='ssh.exe'"))
            using (ManagementObjectCollection rows = s.Get())
                foreach (ManagementObject r in rows)
                    if (Convert.ToString(r["CommandLine"]).Contains(key)) return true;
            return false;
        }

        private static void Integration()
        {
            string dir = T.Scratch("integ");
            Directory.CreateDirectory(Path.Combine(dir, "pd"));
            Environment.SetEnvironmentVariable("PROGRAMDATA", Path.Combine(dir, "pd"));
            // 主机指纹记录在程序目录（测试程序所在目录），每轮从干净状态开始
            File.Delete(AppCfg.KnownHostsPath);

            // 1) 用生产代码生成客户端私钥，放在权限很宽的临时目录里
            MainForm f = NewForm();
            string key = Path.Combine(dir, "client_key");
            ((TextBox)T.Get(f, "txtKey")).Text = key;
            using (System.Windows.Forms.Timer closePub = new System.Windows.Forms.Timer())
            {
                // OnGenKey 结尾会弹出公钥窗口，这里定时把它关掉
                closePub.Interval = 200;
                closePub.Tick += delegate { foreach (Form o in Application.OpenForms) if (o.Text.StartsWith("公钥")) o.Close(); };
                closePub.Start();
                T.Call(f, "OnGenKey");
            }
            T.Check("私钥和公钥已生成", File.Exists(key) && File.Exists(key + ".pub"));
            T.Check("私钥权限已收紧到 3 个主体（本用户/SYSTEM/管理员）", AceCount(key) == 3, AceCount(key) + " 条");

            string aks = Path.Combine(dir, "authorized_keys");
            File.Copy(key + ".pub", aks);
            Qq.TightenKeyAcl(aks, false);
            string hostA = Path.Combine(dir, "hostA"), hostB = Path.Combine(dir, "hostB");
            Keygen("-q -t ed25519 -N \"\" -f \"" + hostA + "\"");
            Keygen("-q -t ed25519 -N \"\" -f \"" + hostB + "\"");
            Qq.TightenKeyAcl(hostA, true);
            Qq.TightenKeyAcl(hostB, true);
            StartServer(hostA, aks);
            StartEcho();

            string hostsPath = Path.Combine(dir, "hosts");
            File.WriteAllText(hostsPath, SampleHosts, Encoding.ASCII);
            MainForm.HostsPath = hostsPath;
            AppCfg.Server = "127.0.0.1";
            AppCfg.Port = SshPort;
            AppCfg.User = Environment.UserName;
            AppCfg.KeyPath = key;
            AppCfg.Rules = new List<Rule>();
            AppCfg.Rules.Add(new Rule("127.0.0.1", "127.0.0.9", EchoPort, EchoPort));
            AppCfg.Rules.Add(new Rule("qq-test.invalid", "127.0.0.10", 8443, 8443));

            bool up = Start(f, 20000);
            T.Check("隧道建立（公钥登录 + 端口转发）", up, Status(f));
            if (!up)
            {
                T.Check("隧道未能建立，后续集成检查无法进行: " + LogText(f), false);
                return;
            }
            T.Check("本地监听 127.0.0.9:" + EchoPort, Listening(f, "127.0.0.9", EchoPort));
            T.Check("本地监听 127.0.0.10:8443", Listening(f, "127.0.0.10", 8443));
            string hosts = ReadShared(hostsPath);
            T.Check("hosts 写入管理块", hosts.StartsWith(SampleHosts) && hosts.Contains(HostsFile.Begin + "\r\n127.0.0.10 qq-test.invalid\r\n" + HostsFile.End));
            string runStatus = WaitStatus(f, delegate(string s) { return s.StartsWith("运行中"); });
            T.Check("状态显示运行中", runStatus.StartsWith("运行中"), runStatus);
            T.Check("数据经隧道往返", EchoThrough("127.0.0.9", EchoPort, "ping-through-tunnel") == "ping-through-tunnel");

            // 2) 看门狗：ssh 被结束后应自动重连
            int oldPid = ((Process)T.Get(f, "sshProc")).Id;
            try { using (Process old = Process.GetProcessById(oldPid)) old.Kill(); } catch { }
            bool reconnected = T.PumpUntil(delegate
            {
                Process p = (Process)T.Get(f, "sshProc");
                return p != null && !p.HasExited && p.Id != oldPid && Listening(f, "127.0.0.9", EchoPort);
            }, 20000);
            T.Check("ssh 进程被结束后 20 秒内自动重连", reconnected, Status(f));
            T.Check("重连后数据仍然往返", EchoThrough("127.0.0.9", EchoPort, "after-reconnect") == "after-reconnect");

            // 3) 停止：默认保留 hosts 映射（域名保持封锁，不会被放行到内网）
            T.Call(f, "StopTunnel");
            T.Pump(1500);
            T.Check("停止后监听消失", !Listening(f, "127.0.0.9", EchoPort) && !Listening(f, "127.0.0.10", 8443));
            T.Check("停止后没有残留 ssh.exe", !SshAliveWith(key));
            T.Check("默认保留 hosts 映射", ReadShared(hostsPath) == hosts);
            T.Check("状态提示映射已保留", Status(f).Contains("保留"), Status(f));

            // 4) 取消「保持映射」后再停止：hosts 清理回原样
            T.Check("再次启动", Start(f, 20000), Status(f));
            ((CheckBox)T.Get(f, "chkKeepHosts")).Checked = false;
            T.Call(f, "StopTunnel");
            bool cleaned = T.PumpUntil(delegate { return ReadShared(hostsPath) == SampleHosts + "\r\n"; }, 8000);
            T.Check("取消保留后停止：hosts 清理回原样", cleaned, ReadShared(hostsPath));
            ((CheckBox)T.Get(f, "chkKeepHosts")).Checked = true;

            // 5) 回归：重连进行中点「停止」不能留下孤儿 ssh.exe
            //    先让服务端下线，使重连一直失败，再在它反复尝试期间停止
            StartServer(hostA, aks);
            T.Check("重新启动隧道", Start(f, 20000), Status(f));
            T.Note("停掉服务端，结束 ssh，等看门狗开始重连");
            StopServer();
            int curPid = ((Process)T.Get(f, "sshProc")).Id;
            using (Process k = Process.GetProcessById(curPid)) k.Kill();   // 不能释放窗体自己持有的那个 Process 对象
            T.Pump(4500);   // 等看门狗发起重连（会失败并退避）
            T.Note("重连进行中点「停止」");
            T.Call(f, "StopTunnel");
            T.Pump(12000);
            T.Check("重连过程中停止：没有孤儿 ssh.exe", !SshAliveWith(key));
            T.Check("停止后看门狗不再拉起隧道", !(bool)T.Get(f, "tunnelOn") && !Listening(f, "127.0.0.9", EchoPort));

            // 5b) 回归：一次启动还没结束又点「启动」不会重复启动；点「停止」后可以立刻重新启动
            int starts = CountOf(LogText(f), "正在启动隧道，共");   // 日志里累计的启动次数
            T.Call(f, "StartTunnel");            // 服务端没开：这次启动会在"等待本地监听"里停最多 8 秒
            T.Call(f, "StartTunnel");
            T.Check("启动进行中再次点启动被拒绝",
                CountOf(LogText(f), "正在启动隧道，共") == starts + 1 && LogText(f).Contains("隧道正在启动"), LogText(f));
            T.Call(f, "StopTunnel");
            T.Call(f, "StartTunnel");            // 上一次启动还在收尾，这一次应当被正常接受
            T.Check("停止后立即重新启动被接受", CountOf(LogText(f), "正在启动隧道，共") == starts + 2, LogText(f));
            T.Pump(11000);                       // 等两次启动都结束（服务端没开，都起不来）
            T.Check("两次启动都结束后没有残留 ssh.exe", SshProcs().Count == 0, SshProcs().Count + " 个");
            T.Check("被取代的那次启动不会把状态改掉", Status(f) == "启动失败", Status(f));
            T.Call(f, "StopTunnel");

            // 6) B 重装后主机指纹变化：ssh 拒绝连接，「重置主机指纹」后恢复
            T.Note("服务端换一把主机密钥");
            StartServer(hostB, aks);
            bool upAfterChange = Start(f, 15000);
            T.Pump(1500);
            T.Check("主机指纹变化时隧道起不来", !upAfterChange, Status(f));
            T.Check("日志给出重置指纹的提示", LogText(f).Contains("重置主机指纹"));
            T.Call(f, "OnResetHostKey");
            T.Check("重置指纹后隧道恢复", Start(f, 20000), Status(f));

            // 8) 回归：过期的 hosts 操作会被放弃（快速"停止 → 启动"时，排队中的清理不会把刚写入的映射删掉）
            string withBlock = ReadShared(hostsPath);
            int staleEpoch = (int)T.Call(f, "NewHostsIntent");
            T.Call(f, "NewHostsIntent");                        // 又来一次新的意图，上面拿到的代号已过期
            bool staleDone = (bool)T.Call(f, "UpdateHosts", AppCfg.Rules, true, staleEpoch, 15, true, null);
            T.Check("过期的清理被放弃，hosts 原样未动", !staleDone && ReadShared(hostsPath) == withBlock, ReadShared(hostsPath));

            // 9) 回归：hosts 被别的程序独占时启动 —— 隧道照常建立，状态明确提示写不进去，占用解除后自动补写
            T.Call(f, "StopTunnel");                           // 默认保留映射
            File.WriteAllText(hostsPath, SampleHosts + "\r\n", Encoding.ASCII);   // 让启动时必须重写映射
            using (FileStream hold = new FileStream(hostsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                bool upLocked = Start(f, 30000);               // 启动时写 hosts 会重试 3 秒后放弃
                T.Check("hosts 被占用时隧道仍然建立", upLocked, Status(f));
                string lockedStatus = WaitStatus(f, delegate(string s) { return s.Contains("hosts 写入失败"); });
                T.Check("状态提示 hosts 写入失败", lockedStatus.Contains("hosts 写入失败"), lockedStatus);
            }
            bool repaired = T.PumpUntil(delegate
            {
                return Status(f).Contains("已恢复") && ReadShared(hostsPath).Contains(HostsFile.Begin);
            }, 20000);
            T.Check("占用解除后看门狗自动补写映射", repaired, Status(f) + " / " + ReadShared(hostsPath));

            // 10) 回归：自检只读不存，不会改动隧道正在使用的规则
            List<Rule> running = AppCfg.Rules;
            DataGridView uiGrid = (DataGridView)T.Get(f, "grid");
            uiGrid.Rows.Add("extra-test.invalid", "127.0.0.11", "443", "443");
            T.Call(f, "SelfCheck");
            uiGrid.Rows.RemoveAt(uiGrid.Rows.Count - 2);      // 最后一行是"新增行"占位
            T.Check("自检不改动正在生效的规则", Object.ReferenceEquals(AppCfg.Rules, running) && running.Count == 2,
                AppCfg.Rules.Count + " 条");

            // 7) 退出：Job Object 保证 ssh.exe 随本程序一起结束
            T.Call(f, "ExitApp");
            T.Pump(1000);
            T.Check("退出后没有残留 ssh.exe", !SshAliveWith(key));
            T.Check("保留映射模式下退出不动 hosts", ReadShared(hostsPath).Contains(HostsFile.Begin));
        }
    }
}
