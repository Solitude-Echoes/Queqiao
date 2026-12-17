using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Queqiao;
using QueqiaoA;
using QueqiaoB;

namespace QTest
{
    // 真实环境测试。需要管理员权限，会改动系统，所以不进默认的 tests\run.cmd，由 tests\run_real.cmd 单独运行。
    //
    // 单机模拟两机：本机的测试 sshd（127.0.0.1:2222）扮演 B 机，隧道和 TUN 的出站经它回到本机再出去。
    // 会动系统的四处：
    //   1. TUN 进程模式：创建虚拟网卡 QueqiaoTun（首次使用会装 Wintun 内核驱动），运行期间接管默认路由和域名解析；
    //   2. 外网隔离：阻断范围收窄到只拦一个探针地址（公网网站的一个 IP），机器上其它流量一概不碰；
    //   3. B 端防火墙规则「Queqiao SSH」：真实的添加、就地更新、删除；
    //   4. 运行真实的 Queqiao.exe 验证角色选择、单实例（在临时目录里的副本上运行）。
    //
    // 保险：一开始就拉起一个独立的"保险丝"进程，到时间还没被叫停，就结束测试目录下的 TUN 引擎、测试 sshd 和测试程序本身，
    // 删除隔离规则、刷新 DNS。测试进程自己卡死或崩了，机器也会恢复原状
    internal static class TestReal
    {
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
        private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

        private const string RoleTitle = "鹊桥 · 选择本机角色";
        private const string MainTitle = "鹊桥 Queqiao";
        private const string SshRule = "Queqiao SSH";
        private const string Probe = "www.baidu.com";        // 流量探针：国内可达的公网站点
        private const string ProbeOther = "www.qq.com";      // 隔离测试里"不受影响"的对照站点
        private const int SshPort = 2222;

        private static Process server, fuse;
        private static string buildDir, sshdDir, repoDir, clientKey, lanAlias, selfName;

        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            buildDir = AppInfo.Dir;
            selfName = Process.GetCurrentProcess().ProcessName + ".exe";
            if (args.Length > 0 && args[0] == "child") return ChildMain(args);

            sshdDir = args.Length > 0 && args[0].Length > 0 ? args[0] : null;
            string tunDir = args.Length > 1 && args[1].Length > 0 ? args[1] : null;
            repoDir = args.Length > 2 && args[2].Length > 0 ? args[2] : null;
            if (sshdDir == null)
            {
                Console.WriteLine("用法: TestReal <含 sshd.exe 的目录> [含 mihomo.exe 的目录] [仓库根目录]");
                return 2;
            }
            string root = Path.Combine(Path.GetTempPath(), "qq_test_real_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            T.Init(root);
            string hosts = Path.Combine(root, "hosts");
            File.WriteAllText(hosts, "# test hosts\r\n10.0.0.5 intranet.portal\r\n", Encoding.ASCII);
            QueqiaoA.MainForm.HostsPath = hosts;             // 绝不碰真实的 hosts
            BCfg.BaseDir = root;
            BCfg.IniPath = Path.Combine(root, "queqiao-b.ini");
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            bool sshRuleOurs = false, online = false;

            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    T.Check("界面线程未处理异常: " + e.Exception.Message, false, e.Exception.ToString());
                };
                Theme.Simulate = true;
                Theme.SetFactor(1f);

                T.Section("开始之前");
                T.Check("以管理员身份运行", Net.IsAdmin());
                T.Check("测试 sshd 可用", File.Exists(Path.Combine(sshdDir, "sshd.exe")), sshdDir);
                T.Check("本机 2222 端口是空的（测试 sshd 要用）", !TcpOk("127.0.0.1", SshPort, 500));
                // TUN 组件：从 vendor\tun 拷到测试程序旁边的 bin\，程序里的哈希校验才认
                if (tunDir != null && File.Exists(Path.Combine(tunDir, "mihomo.exe")))
                {
                    Directory.CreateDirectory(Path.Combine(buildDir, "bin"));
                    File.Copy(Path.Combine(tunDir, "mihomo.exe"), Path.Combine(buildDir, "bin", "mihomo.exe"), true);
                    File.Copy(Path.Combine(tunDir, "wintun.dll"), Path.Combine(buildDir, "bin", "wintun.dll"), true);
                }
                bool tunReady = TunFiles.Check(buildDir) == null;
                T.Check("TUN 组件就绪且哈希校验通过", tunReady, TunFiles.Check(buildDir) ?? TunFiles.Status(buildDir));
                bool foreignSshRule = RuleExists(SshRule);
                T.Check("机器上没有别人的「Queqiao SSH」规则（有则不动它，跳过防火墙测试）", !foreignSshRule);
                T.Check("机器上没有残留的外网隔离规则", !AnyIsolateRule());
                T.Check("没有残留的 QueqiaoTun 网卡", Nics.Find(TunConfig.Device) == null);
                T.Check("机器上没有测试留下的 TUN 引擎", !OurMihomoAlive());
                T.Check("识别到上网用的网卡", LanNic().Length > 0, LanNic());
                StartFuse();

                T.Section("基础连通性（开 TUN 之前的对照）");
                online = Baseline();
                if (!online) Console.WriteLine("  (这台机器现在访问不了公网探针站点，依赖外网的检查将被跳过)");

                T.Section("R1 启动与角色（运行真实的 Queqiao.exe）");
                if (repoDir != null && File.Exists(Path.Combine(repoDir, "Queqiao.exe"))) EntryPoints();
                else Console.WriteLine("  (未提供仓库根目录或没有 Queqiao.exe，跳过；先运行 build.cmd)");

                T.Section("R2 B 端防火墙规则（真实 netsh）");
                if (!foreignSshRule) sshRuleOurs = FirewallReal();

                T.Section("R3 TUN 进程模式（真实网卡、真实路由、真实流量）");
                if (tunReady) TunReal(online);

                T.Section("R4 外网隔离（阻断范围收窄到一个探针地址）");
                IsolationReal(online);
            }
            catch (Exception ex)
            {
                T.Check("未处理异常: " + ex.Message, false, ex.ToString());
            }
            finally
            {
                Cleanup();
            }

            T.Section("收尾");
            Until(delegate { return NoLeftovers(); }, 15000);
            T.Check("没有残留的测试进程（TUN 引擎、测试 sshd、子进程）", NoLeftovers());
            T.Check("外网隔离规则已全部移除", !AnyIsolateRule());
            if (sshRuleOurs) T.Check("测试加的「Queqiao SSH」规则已删除", !RuleExists(SshRule));
            T.Check("QueqiaoTun 网卡已消失", Until(delegate { return Nics.Find(TunConfig.Device) == null; }, 20000));
            Cmd.Run("ipconfig", "/flushdns", 15000);
            T.Pump(1500);
            T.Check("收尾之后机器照常上网", !online || (FirstV4(Probe) != null && Https(Probe, 20000) != null));
            try { Directory.Delete(root, true); } catch { }
            try { Directory.Delete(Path.Combine(buildDir, "bin"), true); } catch { }
            return T.Finish();
        }

        // ---------- 通用辅助 ----------

        private static bool Until(Func<bool> cond, int ms)
        {
            DateTime end = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < end) { Application.DoEvents(); if (cond()) return true; Thread.Sleep(40); }
            Application.DoEvents();
            return cond();
        }

        private static string Netsh(string args) { return Cmd.Run("netsh", args, 30000).Output; }

        private static bool RuleExists(string name) { return Netsh("advfirewall firewall show rule name=\"" + name + "\"").Contains(name); }

        private static bool AnyIsolateRule()
        {
            foreach (string n in IsolatePolicy.AllRules) if (RuleExists(n)) return true;
            return false;
        }

        private static void KillRules()
        {
            foreach (string n in IsolatePolicy.AllRules) Cmd.Run("netsh", "advfirewall firewall delete rule name=\"" + n + "\"", 30000);
        }

        private static int CountOf(string text, string part)
        {
            int n = 0;
            for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
            return n;
        }

        // netsh show rule 输出里某个字段的内容（"字段名:   值" 那一行冒号后面的文字）
        private static string Field(string show, string label)
        {
            foreach (string raw in show.Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith(label, StringComparison.Ordinal)) continue;
                int at = line.IndexOf(':');
                if (at >= 0) return line.Substring(at + 1).Trim();
            }
            return "";
        }

        private static bool TcpOk(string ip, int port, int timeoutMs)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(ip, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    c.EndConnect(ar);
                    return true;
                }
            }
            catch { return false; }
        }

        // Dns.GetHostAddresses 没有超时参数：放到线程里等
        private static IPAddress[] Resolve(string host, int timeoutMs)
        {
            IPAddress[] result = null;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { result = Dns.GetHostAddresses(host); } catch { result = new IPAddress[0]; }
            });
            DateTime end = DateTime.Now.AddMilliseconds(timeoutMs);
            while (result == null && DateTime.Now < end) { Application.DoEvents(); Thread.Sleep(30); }
            return result ?? new IPAddress[0];
        }

        private static IPAddress FirstV4(string host)
        {
            foreach (IPAddress a in Resolve(host, 15000)) if (a.AddressFamily == AddressFamily.InterNetwork) return a;
            return null;
        }

        // 一条保持着打开的 HTTPS 连接（发过请求、读到应答头）。用完由调用方 Dispose
        private sealed class Conn : IDisposable
        {
            public TcpClient Tcp;
            public SslStream Ssl;
            public string Head;
            public void Dispose() { try { if (Ssl != null) Ssl.Dispose(); } catch { } try { if (Tcp != null) Tcp.Close(); } catch { } }
        }

        private static Conn Open(string host, int timeoutMs)
        {
            Conn c = new Conn();
            try
            {
                c.Tcp = new TcpClient();
                c.Tcp.ReceiveTimeout = 10000;
                c.Tcp.SendTimeout = 10000;
                IAsyncResult ar = c.Tcp.BeginConnect(host, 443, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { c.Dispose(); return null; }
                c.Tcp.EndConnect(ar);
                c.Ssl = new SslStream(c.Tcp.GetStream(), false, delegate(object s, X509Certificate cert, X509Chain chain, SslPolicyErrors e) { return true; });
                c.Ssl.AuthenticateAsClient(host, new X509CertificateCollection(), (SslProtocols)3072, false);
                byte[] req = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: " + host + "\r\nUser-Agent: queqiao-real-test\r\nConnection: keep-alive\r\n\r\n");
                c.Ssl.Write(req, 0, req.Length);
                byte[] buf = new byte[2048];
                int n = c.Ssl.Read(buf, 0, buf.Length);
                c.Head = n > 0 ? Encoding.ASCII.GetString(buf, 0, Math.Min(n, 40)).Replace("\r\n", " ") : "";
                return c;
            }
            catch { c.Dispose(); return null; }
        }

        // 访问一次 https 站点，返回应答头的前几个字节；连不上返回 null
        private static string Https(string host, int timeoutMs)
        {
            using (Conn c = Open(host, timeoutMs)) { return c == null ? null : c.Head; }
        }

        private static string Controller(int port, string secret, string path)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + path);
                req.Proxy = null;
                req.KeepAlive = false;
                req.Timeout = 4000;
                if (secret != null) req.Headers.Add("Authorization", "Bearer " + secret);
                using (HttpWebResponse r = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(r.GetResponseStream(), Encoding.UTF8))
                    return ((int)r.StatusCode) + "\n" + sr.ReadToEnd();
            }
            catch (WebException we)
            {
                HttpWebResponse r = we.Response as HttpWebResponse;
                return r == null ? "0\n" + we.Message : ((int)r.StatusCode) + "\n";
            }
        }

        // mihomo 的 /connections 里有没有"某个程序、走某条链"的连接
        private static bool ConnectionsHas(string body, string processName, string chain)
        {
            foreach (string block in body.Split(new string[] { "{\"id\":" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!block.Contains("\"process\":\"" + processName + "\"")) continue;
                if (block.Contains("\"chains\":[\"" + chain + "\"]")) return true;
            }
            return false;
        }

        private static string Brief(string s) { return s == null ? "" : (s.Length <= 300 ? s : s.Substring(0, 300) + "…"); }

        private static string Log(QueqiaoA.MainForm f) { return ((TextBox)T.Get(f, "txtLog")).Text; }

        private static string Status(QueqiaoA.MainForm f) { return ((Label)T.Get(f, "lblStatus")).Text; }

        private static string LastLog(QueqiaoA.MainForm f)
        {
            string[] lines = Log(f).Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return (lines.Length == 0 ? "" : lines[lines.Length - 1].Trim()) + " / 状态：" + Status(f);
        }

        private static string LanNic()
        {
            if (lanAlias != null) return lanAlias;
            lanAlias = "";
            NicItem best = null;
            foreach (NicItem n in Nics.All())
            {
                if (!n.Up || n.Gateways.Count == 0 || n.IPv4.Count == 0 || n.LooksVirtual) continue;
                if (n.Alias.StartsWith(TunConfig.Device, StringComparison.OrdinalIgnoreCase)) continue;
                if (best == null || (n.Wired && !best.Wired)) best = n;
            }
            if (best != null) lanAlias = best.Alias;
            return lanAlias;
        }

        private static void Keygen(string args)
        {
            Cmd.Result r = Cmd.Run(Path.Combine(sshdDir, "ssh-keygen.exe"), args, 20000, Cmd.Utf8);
            if (!r.Ok) throw new Exception("ssh-keygen 失败: " + r.Output);
        }

        // 测试用的密钥对：客户端私钥给 A 端，公钥放进测试 sshd 认的 authorized_keys
        private static void SetupKeys()
        {
            if (clientKey != null) return;
            string dir = T.Scratch("link");
            clientKey = Path.Combine(dir, "client_key");
            Keygen("-q -t ed25519 -N \"\" -f \"" + clientKey + "\"");
            Qq.TightenKeyAcl(clientKey, true);
            string aks = Path.Combine(dir, "authorized_keys");
            File.Copy(clientKey + ".pub", aks);
            Qq.TightenKeyAcl(aks, false);
        }

        // 本机的测试 sshd：扮演 B 机，只监听 127.0.0.1:2222，只认测试生成的公钥（和 TestA 的集成测试同一个做法）
        private static void StartServer()
        {
            StopServer();
            string hostKey = Path.Combine(T.Root, "host_key");
            if (!File.Exists(hostKey)) Keygen("-q -t ed25519 -N \"\" -f \"" + hostKey + "\"");
            Qq.TightenKeyAcl(hostKey, true);
            string cfg = Path.Combine(T.Root, "sshd_config");
            File.WriteAllText(cfg, "Port " + SshPort + "\nListenAddress 127.0.0.1\nHostKey " + hostKey
                + "\nAuthorizedKeysFile " + Path.Combine(T.Root, "link", "authorized_keys") + "\nPubkeyAuthentication yes\nPasswordAuthentication no\nAllowTcpForwarding yes\n");
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(sshdDir, "sshd.exe"), "-f \"" + cfg + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            server = new Process();
            server.StartInfo = psi;
            server.Start();
            if (!Until(delegate { return TcpOk("127.0.0.1", SshPort, 300); }, 10000))
            {
                string err = "";
                try { if (server.HasExited) err = server.StandardError.ReadToEnd(); } catch { }
                throw new Exception("测试 sshd 没能监听 " + SshPort + "：" + err);
            }
        }

        private static void StopServer()
        {
            if (server != null) { try { if (!server.HasExited) server.Kill(); } catch { } server = null; }
        }

        // A 端配置：连测试 sshd。tun = 开 TUN 进程模式（列表里放测试程序自己所在的目录）；isolate = 开外网隔离
        private static void Configure(bool tun, bool isolate, int socksPort, string isolateExcept)
        {
            string root = T.Root;
            AppCfg.BaseDir = root;
            AppCfg.IniPath = Path.Combine(root, "queqiao-a.ini");
            AppCfg.Server = "127.0.0.1";
            AppCfg.Port = SshPort;
            AppCfg.User = Environment.UserName;
            AppCfg.KeyPath = clientKey;
            AppCfg.NicAlias = "";
            AppCfg.AutoNic = false;
            AppCfg.LanAlias = LanNic();
            AppCfg.Tun = tun;
            AppCfg.TunProcs = new List<string> { buildDir };
            AppCfg.Socks = false;
            AppCfg.SocksPort = socksPort;
            AppCfg.Isolate = isolate;
            AppCfg.IsolateExcept = isolateExcept;
            AppCfg.LaunchPath = "";
            AppCfg.KnownHostsPath = Path.Combine(root, "known_hosts");
            AppCfg.Rules = new List<Rule>();
            AppCfg.Rules.Add(new Rule("qq-test.invalid", "127.0.0.10", 8443, 8443));
            AppCfg.Warnings.Clear();
            // 窗体构造时会从 ini 读一遍配置：先落盘，读回来的才是这里设置的值
            AppCfg.SaveTo(AppCfg.IniPath);
        }

        private static QueqiaoA.MainForm NewAForm(bool tun, bool isolate, string isolateExcept)
        {
            QueqiaoA.MainForm f = new QueqiaoA.MainForm();
            T.ShowHidden(f);
            ((NotifyIcon)T.Get(f, "tray")).Visible = false;
            T.Pump(1500);           // 让启动时的"残留清理"先跑完，免得和随后的隔离规则打架
            T.Check("测试配置已生效（窗体启动后仍是测试设置的那一套）", AppCfg.Tun == tun && AppCfg.Isolate == isolate && AppCfg.IsolateExcept == isolateExcept && AppCfg.Rules.Count == 1,
                "tun=" + AppCfg.Tun + " isolate=" + AppCfg.Isolate + " except=" + Brief(AppCfg.IsolateExcept) + " rules=" + AppCfg.Rules.Count);
            return f;
        }

        // 点「启动鹊桥」。返回隧道是否建立；withTun 时还要等 TUN 引擎的结论
        private static bool BeginTunnel(QueqiaoA.MainForm f, bool withTun)
        {
            File.Delete(AppCfg.KnownHostsPath);
            T.Call(f, "StartTunnel");
            if (!Until(delegate { return (bool)T.Get(f, "tunnelOn") || Status(f) == "启动失败"; }, 30000)) return false;
            if (Status(f) == "启动失败") return false;
            if (!withTun) return true;
            Until(delegate
            {
                return (bool)T.Get(f, "tunOn") || Log(f).Contains("TUN 进程模式未能启动") || Log(f).Contains("TUN 进程模式不可用") || Log(f).Contains("TUN 启动异常");
            }, 45000);
            return (bool)T.Get(f, "tunOn");
        }

        private static void EndTunnel(QueqiaoA.MainForm f)
        {
            try { T.Call(f, "StopTunnel"); } catch { }
            Until(delegate { return !(bool)T.Get(f, "tunnelOn") && !OurMihomoAlive() && Nics.Find(TunConfig.Device) == null; }, 25000);
            T.Set(f, "exiting", true);
            try { f.Close(); } catch { }
        }

        // 保险丝
        private static void StartFuse()
        {
            string script = "Start-Sleep -Seconds 1200; "
                + "Get-Process -Name mihomo,TestReal -ErrorAction SilentlyContinue | Where-Object { $_.Path -like '" + buildDir + "\\*' } | Stop-Process -Force; "
                + "Get-Process -Name sshd,sshd-session -ErrorAction SilentlyContinue | Where-Object { $_.Path -like '" + sshdDir + "\\*' } | Stop-Process -Force; ";
            foreach (string n in IsolatePolicy.AllRules) script += "netsh advfirewall firewall delete rule name=\"" + n + "\" | Out-Null; ";
            script += "Start-Sleep -Seconds 3; Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'QueqiaoTun*' } | ForEach-Object { Get-NetRoute -InterfaceIndex $_.ifIndex -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue }; ipconfig /flushdns | Out-Null";
            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            fuse = Process.Start(psi);
        }

        private static void StopFuse()
        {
            if (fuse == null) return;
            try { if (!fuse.HasExited) fuse.Kill(); } catch { }
            fuse = null;
        }

        // 只认"从测试目录启动的"进程：机器上可能跑着用户自己的代理内核，绝不能碰
        private static bool Under(Process p, string dir)
        {
            string path = "";
            try { path = p.MainModule.FileName; } catch { }
            return path.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }

        private static Process OurMihomo()
        {
            foreach (Process p in Process.GetProcessesByName("mihomo")) if (Under(p, buildDir)) return p;
            return null;
        }

        private static bool OurMihomoAlive() { return OurMihomo() != null; }

        private static bool NoLeftovers()
        {
            if (OurMihomoAlive()) return false;
            foreach (Process p in Process.GetProcessesByName("TestReal")) if (Under(p, buildDir) && p.Id != Process.GetCurrentProcess().Id) return false;
            foreach (string name in new string[] { "sshd", "sshd-session" })
                foreach (Process p in Process.GetProcessesByName(name)) if (Under(p, sshdDir)) return false;
            return true;
        }

        private static void KillOurs()
        {
            foreach (Process p in Process.GetProcessesByName("mihomo")) if (Under(p, buildDir)) { try { p.Kill(); } catch { } }
            foreach (string name in new string[] { "sshd", "sshd-session" })
                foreach (Process p in Process.GetProcessesByName(name)) if (Under(p, sshdDir)) { try { p.Kill(); } catch { } }
            foreach (Process p in Process.GetProcessesByName("TestReal")) if (Under(p, buildDir) && p.Id != Process.GetCurrentProcess().Id) { try { p.Kill(); } catch { } }
        }

        private static void Cleanup()
        {
            StopFuse();
            try
            {
                StopServer();
                KillOurs();
                Thread.Sleep(800);
                KillOurs();
                KillRules();
                Cmd.Run("ipconfig", "/flushdns", 15000);
            }
            catch { }
        }

        // ---------- 基础连通性 ----------

        private static bool Baseline()
        {
            IPAddress a = FirstV4(Probe);
            T.Check("能解析 " + Probe, a != null, a == null ? "解析失败" : a.ToString());
            string head = Https(Probe, 15000);
            T.Check("能直接访问 https://" + Probe, head != null && head.StartsWith("HTTP/"), head ?? "连接失败");
            return a != null && head != null;
        }

        // ---------- R1 启动与角色 ----------

        private static string TitleOf(Process p, int timeoutMs)
        {
            Until(delegate { p.Refresh(); return p.HasExited || (p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Length > 0); }, timeoutMs);
            p.Refresh();
            return p.MainWindowTitle;
        }

        private static string ClassName(IntPtr h) { StringBuilder sb = new StringBuilder(256); GetClassName(h, sb, 256); return sb.ToString(); }

        private static string ChildTexts(IntPtr h)
        {
            StringBuilder all = new StringBuilder();
            EnumChildWindows(h, delegate(IntPtr c, IntPtr l) { StringBuilder sb = new StringBuilder(512); GetWindowText(c, sb, 512); all.Append(sb.ToString()).Append('|'); return true; }, IntPtr.Zero);
            return all.ToString();
        }

        private static void Kill(Process p)
        {
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); } } catch { }
        }

        private static Process Run(string exe, string dir, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = dir;
            return Process.Start(psi);
        }

        private static void EntryPoints()
        {
            string appDir = T.Scratch("app");
            string exe = Path.Combine(appDir, "Queqiao.exe");
            File.Copy(Path.Combine(repoDir, "Queqiao.exe"), exe, true);
            string prefs = Path.Combine(appDir, "queqiao.ini");

            // 没有记录过角色：先出现角色选择窗口
            Process p1 = Run(exe, appDir, "");
            string t1 = TitleOf(p1, 15000);
            T.Check("第一次启动：出现角色选择窗口", t1 == RoleTitle, t1);
            Kill(p1);

            // 记住了角色：直接进主界面
            File.WriteAllText(prefs, "# Queqiao\r\nrole=B\r\n", Cmd.Utf8);
            Process p2 = Run(exe, appDir, "");
            string t2 = TitleOf(p2, 15000);
            T.Check("记住了角色：直接进入主界面，不再询问", t2 == MainTitle, t2);

            // 已经在运行：第二个实例只提示一句，然后自己退出
            Process p3 = Run(exe, appDir, "/b");
            string t3 = TitleOf(p3, 15000);
            IntPtr h3 = p3.MainWindowHandle;
            string body = h3 == IntPtr.Zero ? "" : ChildTexts(h3);
            T.Check("第二个实例只显示「鹊桥已经在运行」的提示", t3 == "鹊桥" && h3 != IntPtr.Zero && ClassName(h3) == "#32770" && body.Contains("已经在运行"), t3 + " / " + body);
            if (h3 != IntPtr.Zero) PostMessage(h3, 0x0010, IntPtr.Zero, IntPtr.Zero);      // 关掉提示：相当于点了确定
            bool secondGone = p3.WaitForExit(10000);
            T.Check("关掉提示后第二个实例自行退出", secondGone, secondGone ? "" : "仍在运行");
            Kill(p3);
            T.Check("第一个实例不受影响，仍在运行", !p2.HasExited);

            bool closed = p2.CloseMainWindow();
            T.Check("B 机角色：关闭窗口即退出", closed && p2.WaitForExit(10000));
            Kill(p2);

            // 用参数指定角色：不写角色记录
            File.Delete(prefs);
            Process p4 = Run(exe, appDir, "/a");
            string t4 = TitleOf(p4, 15000);
            T.Check("Queqiao.exe /a 以 A 机角色启动", t4 == MainTitle, t4);
            T.Check("用参数指定角色时不写角色记录文件", !File.Exists(prefs));
            p4.CloseMainWindow();
            T.Pump(1500);
            p4.Refresh();
            T.Check("A 机角色：关闭窗口只是收进托盘，程序继续运行", !p4.HasExited);
            Kill(p4);

            // /role：不管记没记住，都重新问一遍
            File.WriteAllText(prefs, "# Queqiao\r\nrole=B\r\n", Cmd.Utf8);
            Process p5 = Run(exe, appDir, "/role");
            string t5 = TitleOf(p5, 15000);
            T.Check("Queqiao.exe /role 重新弹出角色选择", t5 == RoleTitle, t5);
            Kill(p5);
        }

        // ---------- R2 B 端防火墙规则 ----------

        private static bool FirewallReal()
        {
            string pd = T.Scratch("b");
            QueqiaoB.MainForm.ProgramDataDir = pd;
            QueqiaoB.MainForm.SshdConfigDir = Path.Combine(pd, "ssh");
            QueqiaoB.MainForm.SshdConfigPath = Path.Combine(QueqiaoB.MainForm.SshdConfigDir, "sshd_config");
            QueqiaoB.MainForm.SshdConfigBackup = Path.Combine(QueqiaoB.MainForm.SshdConfigDir, "sshd_config.before-queqiao");
            QueqiaoB.MainForm.AdminKeysPath = Path.Combine(QueqiaoB.MainForm.SshdConfigDir, "administrators_authorized_keys");
            QueqiaoB.MainForm.InstallDir = sshdDir;
            BCfg.ResetForTest();
            BCfg.NicAlias = "";
            BCfg.LocalIp = "10.10.10.1";
            BCfg.Prefix = 24;
            BCfg.Port = 22;
            QueqiaoB.MainForm f = new QueqiaoB.MainForm();
            T.ShowHidden(f);
            ((NotifyIcon)T.Get(f, "tray")).Visible = false;
            try
            {
                string err = (string)T.Call(f, "ApplyFirewall");
                string show = Netsh("advfirewall firewall show rule name=\"" + SshRule + "\"");
                T.Check("点「更新防火墙」：规则被真实创建，只放行私有链路网段", err == null && show.Contains(SshRule) && show.Contains("10.10.10.0/24") && !show.Contains("0.0.0.0/0"), err ?? Brief(show));
            T.Check("规则是入站、允许、TCP 22", (Field(show, "本地端口") == "22" || Field(show, "LocalPort") == "22")
                && (Field(show, "方向") == "入" || Field(show, "Direction") == "Inbound") && (Field(show, "操作") == "允许" || Field(show, "Action") == "Allow"), Brief(show));
                T.Call(f, "ApplyFirewall");
                string again = Netsh("advfirewall firewall show rule name=\"" + SshRule + "\"");
                T.Check("再点一次：仍然只有一条规则（就地更新，不重复添加）", RuleCount(again) == 1, Brief(again));

                BCfg.Port = 2222;
                err = (string)T.Call(f, "ApplyFirewall");
                again = Netsh("advfirewall firewall show rule name=\"" + SshRule + "\"");
                T.Check("改端口后规则跟着改成 TCP 2222，仍然只有一条", err == null && (Field(again, "本地端口") == "2222" || Field(again, "LocalPort") == "2222") && RuleCount(again) == 1, err ?? Brief(again));
                BCfg.Port = 22;
                T.Call(f, "ApplyFirewall");

                // 交给产品代码删除（走「还原配置」的路径；确认框由测试框架自动应答）
                T.Call(f, "OnRestore");
                T.Check("「还原配置」把规则删除了", Until(delegate { return !RuleExists(SshRule); }, 20000));
            }
            finally
            {
                T.Set(f, "busy", false);
                try { f.Close(); } catch { }
                Cmd.Run("netsh", "advfirewall firewall delete rule name=\"" + SshRule + "\"", 30000);
            }
            return RuleExists(SshRule);
        }

        // netsh show rule 的输出里一条规则一个名字行（中英文系统都认）
        private static int RuleCount(string show)
        {
            return Math.Max(CountOf(show, "规则名称"), CountOf(show, "Rule Name"));
        }

        // ---------- R3 TUN 进程模式 ----------

        private static void TunReal(bool online)
        {
            SetupKeys();
            StartServer();
            int socksPort = Net.FreeLoopbackPort();
            Configure(true, false, socksPort, "");
            QueqiaoA.MainForm f = NewAForm(true, false, "");
            try
            {
                T.Note("启动隧道与 TUN 引擎：运行期间由它接管默认路由和域名解析");
                if (!BeginTunnel(f, true)) { T.Check("隧道与 TUN 引擎启动成功", false, LastLog(f)); return; }
                CheckTun(f, online, socksPort);
                CrashRecovery(f, online);
            }
            finally
            {
                T.Note("停止隧道与 TUN 引擎");
                EndTunnel(f);
                Cmd.Run("ipconfig", "/flushdns", 15000);
            }
            HardExit(online, socksPort);
        }

        private static void CheckTun(QueqiaoA.MainForm f, bool online, int socksPort)
        {
            T.Check("隧道与 TUN 引擎启动成功", (bool)T.Get(f, "tunnelOn") && (bool)T.Get(f, "tunOn"), LastLog(f));
            if (!((bool)T.Get(f, "tunOn"))) return;
            T.Check("虚拟网卡 QueqiaoTun 已创建", Nics.Find(TunConfig.Device) != null);
            Process mihomo = OurMihomo();
            T.Check("运行的是校验过哈希的那一份引擎（测试目录下的 mihomo.exe）", mihomo != null && !mihomo.HasExited, mihomo == null ? "没找到引擎进程" : "PID " + mihomo.Id);
            T.Check("日志记录了 TUN 已启动", Log(f).Contains("TUN 进程模式已启动"), LastLog(f));
            T.Check("SOCKS 动态转发在监听（TUN 引擎的出口）", TcpOk("127.0.0.1", socksPort, 1500), socksPort.ToString());
            int port = (int)T.Get(f, "tunCtlPort");
            string secret = (string)T.Get(f, "tunSecret");
            T.Check("引擎的控制接口带口令可用", Controller(port, secret, "/version").StartsWith("200"), Brief(Controller(port, secret, "/version")));
            T.Check("控制接口没有口令进不去", Controller(port, null, "/version").StartsWith("401"), Brief(Controller(port, null, "/version")));
            T.Check("状态栏显示运行中", Status(f).StartsWith("运行中"), Status(f));
            if (!online) { T.Note("（这台机器不联网，跳过流量检查）"); return; }

            T.Note("TUN 运行期间：域名解析与访问");
            IPAddress a = FirstV4(Probe);
            T.Check("TUN 运行期间仍能解析域名（域名经隧道由 B 侧解析）", a != null, a == null ? "解析失败" : a.ToString());
            T.Note("列表里的程序（测试程序自己）访问公网");
            using (Conn c = Open(Probe, 25000))
            {
                T.Check("列表里的程序能经 TUN 上网", c != null && c.Head != null && c.Head.StartsWith("HTTP/"), c == null ? "连接失败" : c.Head);
                string conns = Controller(port, secret, "/connections");
                T.Check("这条连接确实走了隧道（引擎记录：进程 = 测试程序，链路 = QUEQIAO）", ConnectionsHas(conns, selfName, "QUEQIAO"), Brief(conns));
            }
            T.Note("对照：不在列表里的程序照常直连");
            Cmd.Result r = Curl(Probe);
            T.Check("不在列表里的程序（curl）照常上网，不经隧道", r.Ok && r.Output.Trim() == "200", r.Output);
        }

        private static Cmd.Result Curl(string host)
        {
            return Cmd.Run(Path.Combine(Environment.SystemDirectory, "curl.exe"), "-s -o NUL -m 25 -w \"%{http_code}\" https://" + host, 45000, Cmd.Utf8);
        }

        private static void CrashRecovery(QueqiaoA.MainForm f, bool online)
        {
            T.Note("强行结束 TUN 引擎，看看看门狗会不会把它拉起来");
            Process old = OurMihomo();
            if (old == null) { T.Check("TUN 引擎在运行（重启测试的前提）", false); return; }
            int oldId = old.Id;
            DateTime killedAt = DateTime.Now;
            old.Kill();
            bool back = Until(delegate
            {
                Process p = OurMihomo();
                return (bool)T.Get(f, "tunOn") && p != null && !p.HasExited && p.Id != oldId;
            }, 90000);
            T.Check("引擎被强行结束后自动重启（最迟 90 秒；通常 10 秒内）", back, back ? ((int)(DateTime.Now - killedAt).TotalMilliseconds + " ms，" + LastLog(f)) : LastLog(f));
            T.Check("日志写明是第 1 次重新启动", Log(f).Contains("正在重新启动（第 1 次）"), LastLog(f));
            T.Check("重启后虚拟网卡仍在", Nics.Find(TunConfig.Device) != null);
            if (!back) return;
            if (online)
            {
                T.Pump(3000);
                Cmd.Result r = Curl(Probe);
                T.Check("重启之后别的程序照常上网", r.Ok && r.Output.Trim() == "200", r.Output);
                using (Conn c = Open(Probe, 25000))
                {
                    T.Check("重启之后列表里的程序仍然走隧道", c != null && c.Head != null && c.Head.StartsWith("HTTP/"), c == null ? "连接失败" : c.Head);
                }
            }
        }

        // 模拟程序被强行结束：另起一个进程跑"隧道 + TUN"，直接杀掉它，看系统会不会恢复原状
        private static void HardExit(bool online, int socksPort)
        {
            T.Note("模拟程序被强行结束：另起一个进程跑隧道 + TUN，然后直接杀掉它");
            string flag = Path.Combine(T.Root, "child.flag");
            ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath,
                "child \"" + T.Root + "\" \"" + flag + "\" " + socksPort + " \"" + sshdDir + "\" " + Process.GetCurrentProcess().Id);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process child = Process.Start(psi);
            try
            {
                bool signaled = Until(delegate { return File.Exists(flag) || child.HasExited; }, 100000);
                string text = File.Exists(flag) ? File.ReadAllText(flag, Encoding.UTF8) : "";
                T.Check("另一个进程里隧道 + TUN 正常启动", signaled && text.StartsWith("ready"), text.Length > 0 ? text : "子进程没有报告结果");
                if (!text.StartsWith("ready")) return;
                T.Check("此时 TUN 引擎在运行、虚拟网卡存在", OurMihomoAlive() && Nics.Find(TunConfig.Device) != null);
                child.Kill();
                child.WaitForExit(10000);
                bool engineGone = Until(delegate { return !OurMihomoAlive(); }, 15000);
                T.Check("程序被强行结束后，TUN 引擎随之结束", engineGone, engineGone ? "" : "引擎进程仍在");
                bool portFree = Until(delegate { return !TcpOk("127.0.0.1", socksPort, 1500); }, 10000);
                T.Check("ssh 隧道也随之结束（SOCKS 端口已释放）", portFree, portFree ? "" : "端口仍被占用");
                T.Check("虚拟网卡消失", Until(delegate { return Nics.Find(TunConfig.Device) == null; }, 20000));
                T.Note("检查机器是否恢复原状");
                Cmd.Run("ipconfig", "/flushdns", 15000);
                T.Pump(1500);
                T.Check("被强行结束后机器照常解析和上网", FirstV4(Probe) != null && (!online || Https(Probe, 20000) != null));
            }
            finally
            {
                try { if (!child.HasExited) child.Kill(); } catch { }
                Cmd.Run("ipconfig", "/flushdns", 15000);
            }
        }

        // ---------- R4 外网隔离 ----------

        // 全部 IPv4 减去一个地址，写成 CIDR 列表（交给产品的"例外网段"，阻断范围就只剩这一个地址）
        private static string Complement(IPAddress target)
        {
            uint t;
            Net.TryToUint(target.ToString(), out t);       // 与产品同一套"地址 → 整数"的换算（不能直接 BitConverter：那是小端的）
            List<string> list = new List<string>();
            uint cur = 0;
            for (int i = 0; i < 32; i++)
            {
                uint bit = 0x80000000u >> i;
                list.Add((t & bit) != 0 ? Net.Cidr(cur, i + 1) : Net.Cidr(cur | bit, i + 1));
                cur |= t & bit;
            }
            return string.Join(",", list.ToArray());
        }

        private static void IsolationReal(bool online)
        {
            IPAddress canary = online ? FirstV4(Probe) : null, other = online ? FirstV4(ProbeOther) : null;
            if (canary == null || other == null || other.Equals(canary)) { T.Check("隔离测试需要两个能访问的公网探针地址", false); return; }
            string lan = LanNic();
            if (lan.Length == 0) { T.Check("隔离测试需要一块能上网的网卡", false); return; }
            T.Check("探针地址现在都能访问（开隔离之前的对照）", TcpOk(canary.ToString(), 443, 8000) && TcpOk(other.ToString(), 443, 8000), canary + " / " + other);
            SetupKeys();
            StartServer();
            string except = Complement(canary);
            Configure(false, true, Net.FreeLoopbackPort(), except);
            QueqiaoA.MainForm f = NewAForm(false, true, except);
            try
            {
                // 保险：算出来的阻断范围不是"只有探针地址"就不往下走，绝不拿这台机器的上网做实验
                if (!IsolatePolicyCheck(f, canary, lan)) return;
                T.Note("启动隧道（勾选了外网隔离）");
                if (!BeginTunnel(f, false)) { T.Check("隧道启动成功", false, LastLog(f)); return; }
                bool iso = Until(delegate { return (bool)T.Get(f, "isolationOn"); }, 20000);
                T.Check("隧道运行后外网隔离生效", iso, LastLog(f));
                string show = Netsh("advfirewall firewall show rule name=\"" + IsolatePolicy.RuleTcp + "\"");
                T.Check("真实的阻断规则已添加：目标是探针地址、出站、阻止", show.Contains(IsolatePolicy.RuleTcp) && show.Contains(canary.ToString())
                    && (Field(show, "方向") == "出" || Field(show, "Direction") == "Outbound") && (Field(show, "操作") == "阻止" || Field(show, "Action") == "Block"), Brief(show));
                T.Check("规则限定在上网用的那块网卡的地址上", show.Contains(((List<string>)T.Get(T.Call(f, "PlanIsolation"), "LocalIps"))[0]), Brief(show));
                bool canaryBlocked = !TcpOk(canary.ToString(), 443, 6000);
                T.Check("阻断范围内：连接探针地址失败", canaryBlocked, canaryBlocked ? "" : "居然连上了");
                T.Check("范围之外的公网地址照常访问", TcpOk(other.ToString(), 443, 8000), other.ToString());
                T.Note("停止隧道");
                T.Call(f, "StopTunnel");
                T.Check("停止后隔离规则全部撤掉", Until(delegate { return !(bool)T.Get(f, "isolationOn") && !AnyIsolateRule(); }, 20000));
                T.Check("撤掉之后探针地址恢复可达", TcpOk(canary.ToString(), 443, 8000));
            }
            finally
            {
                try { EndTunnel(f); } catch { }
                KillRules();
            }
        }

        // 返回 false 表示阻断范围不是只有探针地址（测试不能继续）
        private static bool IsolatePolicyCheck(QueqiaoA.MainForm f, IPAddress canary, string lan)
        {
            object plan = T.Call(f, "PlanIsolation");
            if (plan == null) { T.Check("能算出隔离方案", false); return false; }
            List<string> blocked = (List<string>)T.Get(plan, "BlockedV4");
            List<string> local = (List<string>)T.Get(plan, "LocalIps");
            T.Check("方案选中的是上网用的那块网卡", (string)T.Get(plan, "NicAlias") == lan && local.Count > 0, (string)T.Get(plan, "NicAlias") + " " + string.Join(",", local.ToArray()));
            // 例外网段已经把探针以外的地址全放行了（本机自己的网卡地址、内网网段、网关和 DNS 本来也在放行之列）
            bool ok = (string)T.Get(plan, "Error") == null && blocked.Count == 1 && blocked[0] == canary.ToString();
            T.Check("产品代码算出的阻断范围只有探针地址一个", ok, string.Join(",", blocked.ToArray()));
            if (!ok) Console.WriteLine("  (阻断范围不符，隔离测试到此为止，不启动隧道)");
            return ok;
        }

        // ---------- 子进程模式：被强行结束的那个"程序" ----------

        // TestReal child <测试根目录> <报告文件> <SOCKS 端口> <sshd 目录> <父进程 PID>
        private static int ChildMain(string[] args)
        {
            string root = args[1], flag = args[2];
            int socksPort = int.Parse(args[3]);
            sshdDir = args[4];
            int parent = int.Parse(args[5]);
            T.Root = root;
            clientKey = Path.Combine(root, "link", "client_key");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Msg.Handler = delegate(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon) { return DialogResult.OK; };
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Console.WriteLine("[child] 界面异常: " + e.Exception.Message); };
            Theme.Simulate = true;
            Theme.SetFactor(1f);
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            QueqiaoA.MainForm.HostsPath = Path.Combine(root, "hosts");
            Configure(true, false, socksPort, "");
            QueqiaoA.MainForm f = NewAForm(true, false, "");
            bool ok = BeginTunnel(f, true);
            try { File.WriteAllText(flag, ok ? "ready" : "failed: " + LastLog(f), Encoding.UTF8); } catch { }
            // 挂着等父进程把自己强行结束；父进程自己没了（崩了、被结束了）就正常收摊退出，不留一个接管着路由的孤儿
            while (true)
            {
                Application.DoEvents();
                Thread.Sleep(100);
                try { if (Process.GetProcessById(parent).HasExited) break; }
                catch { break; }
            }
            T.Set(f, "exiting", true);
            try { T.Call(f, "StopTunnel"); } catch { }
            try { f.Close(); } catch { }
            return 0;
        }
    }
}
