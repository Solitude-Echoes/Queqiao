using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Queqiao;
using QueqiaoA;

namespace QTest
{
    // A 端测试：规则/hosts 纯逻辑、界面排版与缩放、本机 sshd + 真实隧道集成，以及 SOCKS、外网隔离、自动配置网卡
    internal static class TestA
    {
        internal static string OpenSsh;     // 测试用 OpenSSH 目录（含 sshd.exe）
        internal static string ShotDir;     // 截图输出目录
        internal static string TunDir;      // TUN 组件目录（含 mihomo.exe、wintun.dll），可选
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
            TunDir = args.Length > 2 && args[2].Length > 0 ? args[2] : null;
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
                Theme.Simulate = true;                  // 排版检查按指定的比例来，不看这台机器的 DPI
                MainForm.Shell = FakeShell.Run;         // netsh 只记录：测试不碰真实的防火墙和网卡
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

        // ---------- TUN 看门狗 ----------

        private static Process fakeEngine;      // 假引擎：一直 ping 回环地址、直到被结束的占位进程
        private static bool adapterUp;          // 假的 QueqiaoTun 网卡有没有出现
        private static bool engineWorks = true; // 假引擎这次能不能让网卡出现
        private static int launches;            // 假引擎被拉起了几次

        // 产品结束引擎后会把这个 Process 对象 Close 掉，之后再问 HasExited 会抛异常：统一按"已结束"算
        private static bool FakeAlive()
        {
            try { return fakeEngine != null && !fakeEngine.HasExited; }
            catch { return false; }
        }

        private static bool FakeDead() { return !FakeAlive(); }

        private static void KillFake()
        {
            adapterUp = false;
            if (fakeEngine == null) return;
            try { if (!fakeEngine.HasExited) fakeEngine.Kill(); fakeEngine.WaitForExit(5000); } catch { }
        }

        // 1.01 开发中真实环境测试发现过：引擎被结束后重拉失败，之后看门狗再也不试（重试条件依赖 tunOn，失败后它已是 false）。
        // 这里把"启动 → 被结束重拉 → 重拉失败 → 到时间自动重试 → 组件缺失不重试"整条路走一遍
        private static void TunWatchdog(MainForm f, int socksPort)
        {
            T.Note("TUN 看门狗（假引擎 + 假网卡）");
            Nics.Provider = delegate
            {
                List<NicItem> list = new List<NicItem>();
                if (adapterUp) list.Add(new NicItem(TunConfig.Device, "Meta Tunnel") { Up = true });
                return list;
            };
            MainForm.TunLauncher = delegate(string exe, string args, DataReceivedEventHandler onLine, Encoding enc)
            {
                launches++;
                adapterUp = engineWorks;
                fakeEngine = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 1800 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true });
                return fakeEngine;
            };
            MainForm.TunAdapterWaitMs = 1500;
            MainForm.TunSettleMs = 300;
            AppCfg.TunProcs = new List<string> { @"C:\Program Files\Example\app.exe" };
            ((CheckBox)T.Get(f, "chkTun")).Checked = true;
            ((TextBox)T.Get(f, "txtSocksPort")).Text = socksPort.ToString();
            try
            {
                T.Check("组件齐全时隧道带着 TUN 启动", Start(f, 20000), Status(f));
                bool on = T.PumpUntil(delegate { return (bool)T.Get(f, "tunOn"); }, 15000);
                T.Check("TUN 引擎被拉起（生成的配置先经真实引擎校验）", on && launches == 1 && LogText(f).Contains("TUN 进程模式已启动")
                    && File.Exists(Path.Combine(AppInfo.Dir, "queqiao-tun.yaml")), Last(f));

                T.Note("结束引擎：看门狗应当重拉");
                KillFake();
                T.Call(f, "WatchTun");
                bool restarted = T.PumpUntil(delegate { return launches == 2 && (bool)T.Get(f, "tunOn") && FakeAlive(); }, 15000);
                T.Check("引擎被结束后看门狗把它重新拉起来", restarted, Last(f));
                T.Check("日志写明是第几次重新启动", LogText(f).Contains("正在重新启动（第 1 次）"), Last(f));

                T.Note("让下一次启动失败（网卡迟迟不出现）");
                engineWorks = false;
                KillFake();
                T.Call(f, "WatchTun");
                bool failed = T.PumpUntil(delegate { return LogText(f).Contains("秒后自动重试"); }, 15000);
                T.Check("重拉失败时日志说明原因，并写明多少秒后自动重试", failed && launches == 3 && LogText(f).Contains("没能在 1 秒内出现"), Last(f));
                T.Check("启动失败的那次没把引擎留在后台", FakeDead());
                int before = launches;
                T.Call(f, "WatchTun");
                T.Pump(800);
                T.Check("还没到重试时间：不重复拉起", launches == before, launches.ToString());

                T.Set(f, "nextTunRetry", DateTime.Now.AddSeconds(-1));      // 把重试时间拨到过去
                engineWorks = true;
                T.Call(f, "WatchTun");
                bool retried = T.PumpUntil(delegate { return launches == before + 1 && (bool)T.Get(f, "tunOn"); }, 15000);
                T.Check("到了时间自动重试，这次成功", retried && LogText(f).Contains("正在重试启动 TUN 引擎（第 2 次）"), Last(f));

                T.Note("拿走引擎文件再结束引擎：组件缺失属于下次也不会成功，不再自动重试");
                string exe = Path.Combine(AppInfo.Dir, "bin", "mihomo.exe");
                File.Move(exe, exe + ".off");
                try
                {
                    int count = launches;
                    KillFake();
                    T.Call(f, "WatchTun");
                    T.Pump(2500);
                    DateTime retry = (DateTime)T.Get(f, "nextTunRetry");
                    T.Check("组件缺失：说明原因，不反复去试", launches == count && retry == DateTime.MaxValue && !(bool)T.Get(f, "tunOn"), "拉起 " + launches + " 次，重试时间 " + retry);
                    T.Set(f, "nextTunRetry", DateTime.Now.AddSeconds(-1));
                    T.Call(f, "WatchTun");
                    T.Pump(800);
                    T.Check("即使过了重试时间，组件缺失时也不再去试", launches == count, launches.ToString());
                }
                finally { File.Move(exe + ".off", exe); }

                T.Call(f, "StopTunnel");
                T.Pump(1500);
                T.Check("停止隧道后引擎结束", !(bool)T.Get(f, "tunOn") && FakeDead(), Last(f));
            }
            finally
            {
                KillFake();
                ((CheckBox)T.Get(f, "chkTun")).Checked = false;
                AppCfg.TunProcs = new List<string>();
                if ((bool)T.Get(f, "tunnelOn")) { T.Call(f, "StopTunnel"); T.Pump(1500); }
                adapterUp = false;
                Nics.Provider = Nics.Default;
                MainForm.TunLauncher = Cmd.Start;
                MainForm.TunAdapterWaitMs = 40000;
                MainForm.TunSettleMs = 3000;
                T.Pump(500);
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
            echo = new TcpListener(IPAddress.Parse("127.0.0.1"), EchoPort);
            echo.Start();
            Thread t = new Thread(new ThreadStart(delegate()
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

        // 经 SOCKS5 代理（ssh -D）连到 B 侧的目标，再发一个词期待原样收到；失败返回 null
        internal static string EchoThroughSocks(int socksPort, int targetPort, string text)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    c.ReceiveTimeout = 8000;
                    c.Connect("127.0.0.1", socksPort);
                    NetworkStream s = c.GetStream();
                    s.Write(new byte[] { 0x05, 0x01, 0x00 }, 0, 3);                       // 你好：不认证
                    byte[] rep = new byte[2];
                    if (s.Read(rep, 0, 2) != 2 || rep[0] != 0x05 || rep[1] != 0x00) return null;
                    // CONNECT 127.0.0.1:targetPort
                    byte[] req = new byte[10] { 0x05, 0x01, 0x00, 0x01, 127, 0, 0, 1, (byte)(targetPort >> 8), (byte)(targetPort & 0xFF) };
                    s.Write(req, 0, req.Length);
                    byte[] head = new byte[4];
                    if (ReadFull(s, head, 4) != 4 || head[1] != 0x00) return null;
                    byte[] rest = new byte[head[3] == 0x01 ? 6 : head[3] == 0x04 ? 18 : 0];
                    if (rest.Length > 0 && ReadFull(s, rest, rest.Length) != rest.Length) return null;
                    byte[] b = Encoding.UTF8.GetBytes(text);
                    s.Write(b, 0, b.Length);
                    byte[] buf = new byte[256];
                    int n = s.Read(buf, 0, buf.Length);
                    return Encoding.UTF8.GetString(buf, 0, n);
                }
            }
            catch { return null; }
        }

        private static int ReadFull(NetworkStream s, byte[] buf, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0) break;
                got += r;
            }
            return got;
        }

        internal static MainForm NewForm()
        {
            T.Messages.Clear();
            FakeShell.Reset();
            MainForm f = new MainForm();
            // 不显示出来的窗体没有句柄，后台线程的日志和界面回调都会被丢弃，所以先隐身显示一次
            T.ShowHidden(f);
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

        // 失败详情里放日志的末尾：原因通常在最后几行，开头被截掉也无所谓
        internal static string Last(MainForm f)
        {
            string t = LogText(f);
            return t.Length <= 500 ? t : "…" + t.Substring(t.Length - 500);
        }

        // 等某个后台操作结束（busyOps 归零）
        internal static bool WaitIdle(MainForm f, int timeoutMs)
        {
            return T.PumpUntil(delegate { return (int)T.Get(f, "busyOps") == 0; }, timeoutMs);
        }

        private static int CountOf(string text, string part)
        {
            int n = 0;
            for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
            return n;
        }

        // 走真实的「启动鹊桥」入口：界面上的配置会被读取、校验并保存。
        // （不能直接调 StartWorker：停止标志 stopRequested 初始为 true，只有这个入口会把它复位）
        // 隧道建立、或者启动失败收尾了，二者任一发生就返回；返回值表示隧道是否建立
        internal static bool Start(MainForm f, int timeoutMs)
        {
            ((TextBox)T.Get(f, "txtServer")).Text = AppCfg.Server;
            ((TextBox)T.Get(f, "txtPort")).Text = AppCfg.Port.ToString();
            ((TextBox)T.Get(f, "txtUser")).Text = AppCfg.User;
            ((TextBox)T.Get(f, "txtKey")).Text = AppCfg.KeyPath;
            T.Call(f, "RefreshGrid");
            int logBefore = LogText(f).Length;
            T.Call(f, "StartTunnel");
            T.PumpUntil(delegate { return (bool)T.Get(f, "tunnelOn") || (!(bool)T.Get(f, "starting") && LogText(f).Length > logBefore); }, timeoutMs);
            return (bool)T.Get(f, "tunnelOn");
        }

        // 调用一个应当在后台线程里完成的操作，返回调用本身占用界面线程的毫秒数（K1：必须立刻返回）
        private static double CallTimed(MainForm f, string method)
        {
            DateTime t0 = DateTime.Now;
            T.Call(f, method);
            return (DateTime.Now - t0).TotalMilliseconds;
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

            T.Check("进程连接的目标：内网 / 本机地址不走隧道", ProcInfo.IsLocalTarget("10.1.2.3") && ProcInfo.IsLocalTarget("192.168.1.1")
                && ProcInfo.IsLocalTarget("127.0.0.1") && ProcInfo.IsLocalTarget("172.20.0.1") && ProcInfo.IsLocalTarget("169.254.1.1"));
            T.Check("进程连接的目标：公网地址走隧道", !ProcInfo.IsLocalTarget("8.8.8.8") && !ProcInfo.IsLocalTarget("198.51.100.5"));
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

        // 容器里的直接子控件都排在了容器范围内
        private static string Overflow(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (!c.Visible) continue;
                if (c.Right > parent.Width + 1 || c.Bottom > parent.Height + 1)
                    return parent.GetType().Name + "/" + c.GetType().Name + " " + c.Right + "x" + c.Bottom + " > " + parent.Width + "x" + parent.Height;
            }
            return null;
        }

        private static void Ui(float dpi, string png)
        {
            float k = 96f / dpi;               // 期望的缩放倍数
            Theme.SetFactor(k);
            MainForm f = null;
            try
            {
                f = NewForm();
                ((TextBox)T.Get(f, "txtKey")).Text = @"C:\Users\operator\.ssh\queqiao_link";
                using (Bitmap bmp = T.Shot(f))
                {
                    Directory.CreateDirectory(ShotDir);
                    bmp.Save(Path.Combine(ShotDir, png), System.Drawing.Imaging.ImageFormat.Png);
                }
                DataGridView grid = (DataGridView)T.Get(f, "grid");
                TextBox log = (TextBox)T.Get(f, "txtLog");
                T.Check("窗口宽度按比例缩放（客户区）", Near(f.ClientSize.Width, 1216 * k), f.ClientSize.Width.ToString());
                T.Check("窗口高度按比例缩放", Near(f.ClientSize.Height, 696 * k), f.ClientSize.Height.ToString());
                T.Check("可滚动范围随缩放（恒等于设计最小尺寸，不随客户区变）", Near(f.AutoScrollMinSize.Width, 976 * k) && Near(f.AutoScrollMinSize.Height, 656 * k),
                    f.AutoScrollMinSize.Width + "x" + f.AutoScrollMinSize.Height);
                T.Check("没有多余滚动条", !f.HorizontalScroll.Visible && !f.VerticalScroll.Visible);
                T.Check("规则表尺寸按比例缩放", Near(grid.Width, 924 * k) && Near(grid.Height, 196 * k), grid.Width + "x" + grid.Height);
                T.Check("日志框不越界", log.Bottom <= f.ClientSize.Height && log.Right <= f.ClientSize.Width);
                T.Check("按钮与字体按比例缩放", Near(((Button)T.Get(f, "btnStart")).Width, 136 * k) && Math.Abs(((Button)T.Get(f, "btnStart")).Font.Size - 10.5f * k) < 0.3f);

                // 三个页面逐个显示：卡片排在页面内，卡片里的控件排在卡片内
                int pages = f.PageCount;
                T.Check("A 端有三个页面", pages == 3, pages.ToString());
                string bad = null;
                string pageName = "";
                for (int i = 0; i < pages && bad == null; i++)
                {
                    f.ShowPage(i);
                    Application.DoEvents();
                    Panel page = f.PageAt(i);
                    bad = Overflow(page);
                    pageName = "第 " + (i + 1) + " 页";
                    foreach (Control card in page.Controls)
                    {
                        if (bad != null) break;
                        if (!card.Visible) continue;
                        bad = Overflow(card);
                    }
                }
                T.Check((k > 1 ? "150%" : "100%") + "：每个页面的卡片和卡片里的控件都不越界", bad == null, pageName + " " + bad);
                f.ShowPage(1);
                Application.DoEvents();

                // 规则表：改远端端口时，域名规则的本地端口应跟着变；IPv4 规则不变。
                // 回环地址用 127.0.0.201 起：表里已有 24 条内置规则占着 127.0.0.2 到 127.0.0.25
                grid.Rows.Add("example.com", "127.0.0.201", "443", "443");
                grid.Rows.Add("9.9.9.9", "127.0.0.202", "8443", "443");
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
                    T.Check("第 2 行 IPv4 规则 本地≠远端 允许通过校验", true);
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

                // 新选项写进 ini（迁移到新机器时能原样读回）
                ((CheckBox)T.Get(f, "chkSocks")).Checked = true;
                ((TextBox)T.Get(f, "txtSocksPort")).Text = "1081";
                ((TextBox)T.Get(f, "txtIsolateExcept")).Text = "203.0.113.0/24";
                AppCfg.IsolateExcept = "203.0.113.0/24";
                ((CheckBox)T.Get(f, "chkAutoNic")).Checked = false;
                string ini = File.ReadAllText(AppCfg.IniPath);
                T.Check("新选项写进 ini", ini.Contains("socks=1") && ini.Contains("isolateexcept=203.0.113.0/24") && ini.Contains("autonic=0"), ini);
                AppCfg.Load();
                T.Check("新选项从 ini 读回", AppCfg.Socks && AppCfg.IsolateExcept == "203.0.113.0/24" && !AppCfg.AutoNic);
                ((CheckBox)T.Get(f, "chkSocks")).Checked = false;
                ((CheckBox)T.Get(f, "chkAutoNic")).Checked = true;

                // 「启动程序」按钮：没有配置时提示去选择，配置后显示程序名（K5：不再写死某个客户端）
                Button launch = (Button)T.Get(f, "btnLaunch");
                string before = launch.Text;
                ((TextBox)T.Get(f, "txtLaunchPath")).Text = @"D:\Apps\ZCode\ZCode.exe";
                AppCfg.LaunchPath = @"D:\Apps\ZCode\ZCode.exe";
                T.Call(f, "UpdateLaunchButton");
                T.Check("启动程序按钮跟随配置的程序", before == "启动程序…" && launch.Text == "启动 ZCode", before + " -> " + launch.Text);
                ((TextBox)T.Get(f, "txtLaunchPath")).Text = "";
                AppCfg.LaunchPath = "";
                T.Call(f, "UpdateLaunchButton");
            }
            finally
            {
                Theme.SetFactor(1f);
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
            return SshCmdContains(key);
        }

        private static bool SshCmdContains(string part)
        {
            using (ManagementObjectSearcher s = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='ssh.exe'"))
            using (ManagementObjectCollection rows = s.Get())
                foreach (ManagementObject r in rows)
                    if (Convert.ToString(r["CommandLine"]).Contains(part)) return true;
            return false;
        }

        // 虚构的示例网卡：内网网卡用的是公网范围的地址（不少单位的内网就是这样），隧道网卡是 USB 网卡
        private static List<NicItem> SampleNics(string usbIp, string usbDescription, string usbName)
        {
            List<NicItem> l = new List<NicItem>();
            NicItem lan = new NicItem("以太网", "Intel(R) Ethernet Connection (7) I219-V");
            lan.Up = true; lan.Wired = true;
            lan.IPv4.Add("198.51.100.166"); lan.Prefix.Add(22);
            lan.Gateways.Add("198.51.100.1"); lan.Dns.Add("198.51.100.2");
            l.Add(lan);
            NicItem usb = new NicItem(usbName, usbDescription);
            usb.Up = true; usb.Wired = true;
            if (usbIp != null) { usb.IPv4.Add(usbIp); usb.Prefix.Add(24); }
            l.Add(usb);
            return l;
        }

        private static void UseSampleNics(string usbIp, string usbDescription)
        {
            UseSampleNics(usbIp, usbDescription, "USB 千兆网卡");
        }

        private static void UseSampleNics(string usbIp, string usbDescription, string usbName)
        {
            string ip = usbIp, desc = usbDescription, name = usbName;
            Nics.Provider = delegate { return SampleNics(ip, desc, name); };
        }

        // remoteip=... 里列出的地址段是否覆盖某个地址
        private static bool RangesCover(string netshArgs, string ip)
        {
            uint a;
            if (!Net.TryToUint(ip, out a)) return false;
            int at = netshArgs.IndexOf("remoteip=", StringComparison.Ordinal);
            if (at < 0) return false;
            string list = netshArgs.Substring(at + 9);
            int end = list.IndexOf(' ');
            if (end >= 0) list = list.Substring(0, end);
            foreach (string r in list.Split(','))
            {
                string[] parts = r.Split('-');
                uint lo, hi;
                if (parts.Length == 2 && Net.TryToUint(parts[0], out lo) && Net.TryToUint(parts[1], out hi) && a >= lo && a <= hi) return true;
            }
            return false;
        }

        private static string FirstCall(string part)
        {
            foreach (string c in FakeShell.Joined.Split('\n'))
                if (c.Contains(part)) return c;
            return "";
        }

        private static void Integration()
        {
            string dir = T.Scratch("integ");
            Directory.CreateDirectory(Path.Combine(dir, "pd"));
            Environment.SetEnvironmentVariable("PROGRAMDATA", Path.Combine(dir, "pd"));
            // 主机指纹记录在程序目录（测试程序所在目录），每轮从干净状态开始
            File.Delete(AppCfg.KnownHostsPath);
            AppCfg.AutoNic = false;         // 集成测试不动网卡（自动配置另有一组用假网卡验证）
            AppCfg.Isolate = false;
            AppCfg.Tun = false;
            AppCfg.Socks = false;

            // 1) 用生产代码生成客户端私钥，放在权限很宽的临时目录里。
            //    K1：生成密钥在后台线程里跑，调用立即返回，界面线程不被卡住
            MainForm f = NewForm();
            // 构造窗体时会读一次配置（可能是别的测试程序留下的 ini），开关要在之后设
            AppCfg.AutoNic = false;
            AppCfg.Isolate = false;
            AppCfg.Tun = false;
            AppCfg.Socks = false;
            string key = Path.Combine(dir, "client_key");
            ((TextBox)T.Get(f, "txtKey")).Text = key;
            using (System.Windows.Forms.Timer closePub = new System.Windows.Forms.Timer())
            {
                // 生成完成后会弹出公钥窗口，这里定时把它关掉
                closePub.Interval = 200;
                closePub.Tick += delegate { foreach (Form o in Application.OpenForms) if (o.Text.StartsWith("公钥")) o.Close(); };
                closePub.Start();
                double genMs = CallTimed(f, "OnGenKey");
                T.Check("生成密钥：调用立即返回，操作转到后台线程", (int)T.Get(f, "busyOps") == 1 && !((Button)T.Get(f, "btnGenKey")).Enabled, genMs.ToString("0") + " ms");
                T.Check("生成密钥不占用界面线程（K1：调用耗时不到 300 毫秒）", genMs < 300, genMs.ToString("0") + " ms");
                bool generated = T.PumpUntil(delegate { return File.Exists(key + ".pub") && (int)T.Get(f, "busyOps") == 0; }, 30000);
                T.Check("私钥和公钥已生成", generated, Last(f));
                T.Pump(400);            // 让公钥窗口弹出并被关掉
            }
            T.Check("生成期间按钮禁用，结束后恢复", ((Button)T.Get(f, "btnGenKey")).Enabled && (int)T.Get(f, "busyOps") == 0);
            T.Check("私钥权限已收紧到 3 个主体（本用户/SYSTEM/管理员）", AceCount(key) == 3, AceCount(key) + " 条");

            // 导出公钥文件：B 端「从文件导入公钥」用它
            T.Call(f, "OnExportPub");
            string exported = Path.Combine(AppCfg.BaseDir, "queqiao-a.pub");
            T.Check("导出公钥：文件内容与 .pub 相同", File.Exists(exported) && File.ReadAllText(exported).Trim() == File.ReadAllText(key + ".pub").Trim());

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

            // K1：测试连接同样在后台线程里做，调用立刻返回，期间界面线程可以继续处理消息
            double testMs = CallTimed(f, "OnTestSsh");
            T.Check("测试连接：调用立即返回，操作转到后台线程", (int)T.Get(f, "busyOps") == 1 && !((Button)T.Get(f, "btnTest")).Enabled, testMs.ToString("0") + " ms");
            T.Check("测试连接不占用界面线程（K1：调用耗时不到 300 毫秒）", testMs < 300, testMs.ToString("0") + " ms");
            bool tested = WaitIdle(f, 20000);
            T.Check("测试连接：完成后恢复按钮", tested && ((Button)T.Get(f, "btnTest")).Enabled);
            T.Check("测试连接：日志里有 B 机返回的用户名（whoami 可能返回 机器名\\账户名 的形式）",
                LogText(f).Contains("测试连接: ") && LogText(f).ToLowerInvariant().Contains(Environment.UserName.ToLowerInvariant()), Last(f));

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

            // 4b) SOCKS5 动态转发（K8）：勾选后 ssh 多开一个 -D，本机支持代理的程序经它可以访问 B 侧能到达的任意 TCP 目标
            int socksPort = Net.FreeLoopbackPort();
            ((CheckBox)T.Get(f, "chkSocks")).Checked = true;
            ((TextBox)T.Get(f, "txtSocksPort")).Text = socksPort.ToString();
            bool socksUp = Start(f, 20000);
            // 这台开发机的临时端口范围是 1024–65535：刚选好的"空闲"端口，在 ssh 绑定它之前可能被别的程序占走。碰到就换一个再来
            for (int attempt = 0; !socksUp && attempt < 3 && LogText(f).Contains("已被其它程序占用"); attempt++)
            {
                socksPort = Net.FreeLoopbackPort();
                ((TextBox)T.Get(f, "txtSocksPort")).Text = socksPort.ToString();
                T.Pump(1500);
                socksUp = Start(f, 20000);
            }
            T.Check("开启 SOCKS 后隧道重新建立", socksUp, Status(f) + " / " + Last(f));
            T.Check("SOCKS 端口在监听", Listening(f, "127.0.0.1", socksPort));
            T.Check("ssh 命令行带 -D 动态转发", SshCmdContains("-D 127.0.0.1:" + socksPort + " "));
            T.Check("经 SOCKS5 访问 B 侧目标并往返", EchoThroughSocks(socksPort, EchoPort, "ping-through-socks") == "ping-through-socks");
            T.Check("域名规则与 SOCKS 同时工作", EchoThrough("127.0.0.9", EchoPort, "rules-still-work") == "rules-still-work");
            T.Call(f, "StopTunnel");
            T.Pump(1500);
            T.Check("停止后 SOCKS 端口关闭", !Listening(f, "127.0.0.1", socksPort));
            ((CheckBox)T.Get(f, "chkSocks")).Checked = false;
            T.PumpUntil(delegate { return ReadShared(hostsPath) == SampleHosts + "\r\n"; }, 8000);

            // 4c) 外网隔离：隧道启动后添加阻断规则，规则限定在内网网卡的地址上，放行内网网段、网关、DNS、隧道网段和例外网段
            UseSampleNics("10.10.10.2", "Realtek USB Gigabit Ethernet");
            AppCfg.LanAlias = "以太网";
            ((TextBox)T.Get(f, "txtIsolateExcept")).Text = "203.0.113.0/24";
            ((CheckBox)T.Get(f, "chkIsolate")).Checked = true;
            FakeShell.Reset();
            T.Check("启用外网隔离后隧道照常建立", Start(f, 20000), Status(f));
            bool isolated = T.PumpUntil(delegate { return FakeShell.Count("advfirewall firewall add rule name=\"Queqiao Isolate Public UDP\"") == 1; }, 8000);
            T.Check("隔离：TCP 与 UDP 各添加一条阻断规则", isolated && FakeShell.Count("advfirewall firewall add rule name=\"Queqiao Isolate Public TCP\"") == 1, FakeShell.Joined);
            string addTcp = FirstCall("advfirewall firewall add rule name=\"Queqiao Isolate Public TCP\"");
            T.Check("隔离：规则限定在内网网卡的地址上，方向是出站阻断", addTcp.Contains("localip=198.51.100.166") && addTcp.Contains("dir=out action=block protocol=TCP"), addTcp);
            T.Check("隔离：公网地址在阻断范围内", RangesCover(addTcp, "8.8.8.8") && RangesCover(addTcp, "203.0.112.1") && RangesCover(addTcp, "203.0.114.1"));
            T.Check("隔离：内网网段、网关、DNS 与例外网段不被阻断", !RangesCover(addTcp, "198.51.100.5") && !RangesCover(addTcp, "198.51.100.1")
                && !RangesCover(addTcp, "198.51.100.2") && !RangesCover(addTcp, "203.0.113.5") && !RangesCover(addTcp, "10.10.10.1"), addTcp);
            T.Check("隔离：先试就地更新，不存在才新建", FakeShell.Joined.IndexOf("set rule name=\"Queqiao Isolate Public TCP\"", StringComparison.Ordinal) >= 0
                && FakeShell.Joined.IndexOf("set rule name=\"Queqiao Isolate Public TCP\"", StringComparison.Ordinal) < FakeShell.Joined.IndexOf("add rule name=\"Queqiao Isolate Public TCP\"", StringComparison.Ordinal));
            T.Call(f, "StopTunnel");
            bool isoRemoved = T.PumpUntil(delegate { return FakeShell.Count("advfirewall firewall delete rule name=\"Queqiao Isolate Public UDP\"") >= 1; }, 8000);
            T.Check("停止后隔离规则被撤掉", isoRemoved && FakeShell.Count("advfirewall firewall delete rule name=\"Queqiao Isolate Public TCP\"") >= 1, FakeShell.Joined);
            ((CheckBox)T.Get(f, "chkIsolate")).Checked = false;
            AppCfg.Isolate = false;

            // 4d) 启动时自动配置隧道网卡：所选网卡没有地址就配上；网卡上有别处来的地址、或只是随手选中的第一项时拒绝
            UseSampleNics(null, "Realtek USB Gigabit Ethernet");
            AppCfg.NicAlias = "USB 千兆网卡";
            AppCfg.AutoNic = true;
            ((CheckBox)T.Get(f, "chkAutoNic")).Checked = true;
            T.Call(f, "RefreshNics");
            FakeShell.Reset();
            T.Check("自动配置：网卡没有地址时启动隧道会把它配成私有链路地址", Start(f, 20000)
                && FakeShell.Count("interface ipv4 set address name=\"USB 千兆网卡\" static 10.10.10.2 255.255.255.0") == 1, Status(f) + " / " + FakeShell.Joined);
            T.Call(f, "StopTunnel");
            T.Pump(1500);

            UseSampleNics("192.168.5.9", "Realtek USB Gigabit Ethernet");       // 这块网卡上有一个别处来的地址
            T.Call(f, "RefreshNics");
            FakeShell.Reset();
            T.Check("自动配置：网卡上有其它网段的地址时拒绝启动", !Start(f, 20000) && Status(f) == "启动失败" && LogText(f).Contains("已有其它网段的地址")
                && FakeShell.Count("set address") == 0, Status(f));
            T.Call(f, "StopTunnel");
            T.Pump(500);

            UseSampleNics(null, "Realtek Gigabit Ethernet", "以太网 2");       // 名字和描述里都没有 USB：只会被当作"列表里的第一项"暂选
            AppCfg.NicAlias = "";
            ((ComboBox)T.Get(f, "cmbNic")).SelectedIndex = -1;
            T.Call(f, "RefreshNics");
            FakeShell.Reset();
            T.Check("自动配置：网卡只是随手选中的第一项时拒绝启动", !Start(f, 20000) && Status(f) == "启动失败" && LogText(f).Contains("还没有选定")
                && FakeShell.Count("set address") == 0, Status(f) + " / " + FakeShell.Joined);
            T.Call(f, "StopTunnel");
            T.Pump(500);
            AppCfg.AutoNic = false;
            ((CheckBox)T.Get(f, "chkAutoNic")).Checked = false;
            Nics.Provider = Nics.Default;
            T.Check("关掉自动配置后不要求选网卡", Start(f, 20000), Status(f));
            T.Call(f, "StopTunnel");
            T.Pump(1500);

            // 4e) TUN 进程模式：组件不在时隧道照常工作，只是 TUN 不可用（有提示）
            int tunSocks = Net.FreeLoopbackPort();
            AppCfg.TunProcs = new List<string> { @"C:\Program Files\Example\app.exe" };
            ((CheckBox)T.Get(f, "chkTun")).Checked = true;
            ((TextBox)T.Get(f, "txtSocksPort")).Text = tunSocks.ToString();
            T.Check("勾选 TUN 但组件缺失：隧道照常建立", Start(f, 20000), Status(f));
            T.Check("勾选 TUN：SOCKS 端口随之打开（TUN 引擎的出口）", Listening(f, "127.0.0.1", tunSocks));
            bool tunLogged = T.PumpUntil(delegate { return LogText(f).Contains("TUN 进程模式"); }, 3000);
            T.Check("勾选 TUN 但组件缺失：日志说明 TUN 不可用，其余功能不受影响", tunLogged && LogText(f).Contains("TUN 进程模式不可用"), Last(f));
            ((CheckBox)T.Get(f, "chkTun")).Checked = false;
            AppCfg.TunProcs = new List<string>();
            T.Call(f, "StopTunnel");
            T.Pump(1500);

            // 4f) TUN 看门狗：组件齐全时，用"假引擎"走一遍启动、被结束后重拉、重拉失败后自动重试。
            //     假引擎只是一个等到被结束才退出的占位进程，虚拟网卡也是假的：不碰真实的网卡和路由
            if (TunDir != null && File.Exists(Path.Combine(TunDir, "mihomo.exe")) && File.Exists(Path.Combine(TunDir, "wintun.dll")))
            {
                string bin = Path.Combine(AppInfo.Dir, "bin");
                Directory.CreateDirectory(bin);
                File.Copy(Path.Combine(TunDir, "mihomo.exe"), Path.Combine(bin, "mihomo.exe"), true);
                File.Copy(Path.Combine(TunDir, "wintun.dll"), Path.Combine(bin, "wintun.dll"), true);
                try { TunWatchdog(f, tunSocks); }
                finally { try { Directory.Delete(bin, true); } catch { } }
            }
            else Console.WriteLine("  (未提供 TUN 组件目录，跳过 TUN 看门狗检查)");

            // 5) 回归：重连进行中点「停止」不能留下孤儿 ssh.exe            //    先让服务端下线，使重连一直失败，再在它反复尝试期间停止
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
                CountOf(LogText(f), "正在启动隧道，共") == starts + 1 && LogText(f).Contains("隧道正在启动"), Last(f));
            T.Call(f, "StopTunnel");
            T.Call(f, "StartTunnel");            // 上一次启动还在收尾，这一次应当被正常接受
            T.Check("停止后立即重新启动被接受", CountOf(LogText(f), "正在启动隧道，共") == starts + 2, Last(f));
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
            double resetMs = CallTimed(f, "OnResetHostKey");
            T.Check("重置主机指纹：调用立即返回，操作转到后台线程", (int)T.Get(f, "busyOps") == 1 && resetMs < 300, resetMs.ToString("0") + " ms");
            bool reset = WaitIdle(f, 20000);
            T.Check("重置主机指纹完成", reset && LogText(f).Contains("已重置主机指纹"), Last(f));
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
            double scMs = CallTimed(f, "SelfCheck");
            uiGrid.Rows.RemoveAt(uiGrid.Rows.Count - 2);      // 最后一行是"新增行"占位
            T.Check("自检不改动正在生效的规则", Object.ReferenceEquals(AppCfg.Rules, running) && running.Count == 2,
                AppCfg.Rules.Count + " 条");
            T.Check("自检在后台线程里做（K1：调用耗时不到 300 毫秒）", scMs < 300, scMs.ToString("0") + " ms");
            T.Check("自检报告包含新功能的检查项", T.PumpUntil(delegate { return LogText(f).Contains("外网隔离:") && LogText(f).Contains("TUN 进程模式:"); }, 8000), Last(f));

            // 7) 退出：Job Object 保证 ssh.exe 随本程序一起结束
            T.Call(f, "ExitApp");
            T.Pump(1000);
            T.Check("退出后没有残留 ssh.exe", !SshAliveWith(key));
            T.Check("保留映射模式下退出不动 hosts", ReadShared(hostsPath).Contains(HostsFile.Begin));
        }
    }
}
