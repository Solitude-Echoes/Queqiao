using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Queqiao;
using QueqiaoA;
using QueqiaoB;

namespace QTest
{
    // 不依赖界面流程和 sshd 服务的那部分：地址与配置的纯逻辑、外网隔离的地址段、TUN 配置、
    // 防火墙规则的就地更新、sshd 配置里的端口、角色选择、按显示器 DPI 缩放
    internal static class TestShared
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref RECT lParam);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point pt, uint flags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int type, out uint dpiX, out uint dpiY);

        private const int WmDpiChanged = 0x02E0;

        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string openssh = args.Length > 0 ? args[0] : null;
            string tunDir = args.Length > 2 && args[2].Length > 0 ? args[2] : null;
            string root = Path.Combine(Path.GetTempPath(), "qq_test_shared_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            T.Init(root);
            try
            {
                Application.EnableVisualStyles();
                Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
                {
                    T.Check("界面线程未处理异常: " + e.Exception.Message, false, e.Exception.ToString());
                };
                T.Section("地址与规则的纯逻辑");
                NetAndRules();
                T.Section("外网隔离：阻断哪些地址段");
                Isolate();
                T.Section("TUN 进程模式：配置生成与组件校验");
                Tun(tunDir);
                T.Section("防火墙规则：就地更新，不留空档");
                FirewallRules();
                T.Section("配置文件：读不懂的行要有提示，写不进去要报错");
                ConfigFiles();
                T.Section("sshd 配置：SSH 端口可配（真实 sshd -T 校验）");
                SshdPort(openssh);
                T.Section("角色选择");
                Role();
                T.Section("按显示器 DPI 缩放");
                Dpi();
            }
            catch (Exception ex)
            {
                T.Check("未处理异常: " + ex.Message, false, ex.ToString());
            }
            finally { try { Directory.Delete(root, true); } catch { } }
            return T.Finish();
        }

        // ---------- 地址与规则 ----------

        private static void NetAndRules()
        {
            uint v; int p;
            T.Check("IPv4 与整数互转", Net.TryToUint("10.10.10.1", out v) && Net.FromUint(v) == "10.10.10.1");
            T.Check("CIDR 解析（主机位清零）", Net.TryParseCidr("198.51.100.166/22", out v, out p) && p == 22 && Net.FromUint(v) == "198.51.100.0");
            T.Check("CIDR 拒绝非法输入", !Net.TryParseCidr("198.51.100.166/33", out v, out p) && !Net.TryParseCidr("abc/8", out v, out p) && !Net.TryParseCidr("", out v, out p));
            T.Check("单个地址按 /32 处理", Net.TryParseCidr("8.8.8.8", out v, out p) && p == 32);
            T.Check("所在子网", Net.Subnet("10.10.10.1", 24) == "10.10.10.0/24");
            T.Check("子网判断", Net.InSubnet(0x0A0A0A01u, 0x0A0A0A00u, 24) && !Net.InSubnet(0x0A0A0B01u, 0x0A0A0A00u, 24));
            T.Check("私有链路地址：回环和 0.x 不行", Net.IsRoutableIpv4("10.10.10.2") && !Net.IsRoutableIpv4("127.0.0.1") && !Net.IsRoutableIpv4("0.1.2.3") && !Net.IsRoutableIpv4("abc"));
            int port = Net.FreeLoopbackPort();
            T.Check("能找到一个空闲的回环端口", port > 0 && port < 65536, port.ToString());

            int prefix;
            T.Check("私有链路地址校验", RuleTable.ValidateLinkIp("10.10.10.2", out prefix, "24", "IP ") == "10.10.10.2" && prefix == 24);
            T.Check("前缀越界 被拒绝", Throws(delegate { RuleTable.ValidateLinkIp("10.10.10.2", out prefix, "33", "IP "); }, "前缀无效"));
            T.Check("SOCKS 端口与规则监听冲突 被拒绝",
                Throws(delegate { RuleTable.ValidateSocksPort(8443, new List<Rule> { new Rule("a.com", "127.0.0.1", 8443, 8443) }); }, "冲突"));
            RuleTable.ValidateSocksPort(8443, new List<Rule> { new Rule("a.com", "127.0.0.2", 8443, 8443) });
            T.Check("SOCKS 端口与规则回环 IP 不同 允许（-D 只绑 127.0.0.1）", true);
            T.Check("SOCKS 端口越界 被拒绝", Throws(delegate { RuleTable.ValidateSocksPort(70000, new List<Rule>()); }, "无效"));
        }

        // ---------- 外网隔离 ----------

        // address 是否落在 "a.b.c.d-e.f.g.h" 列表的某一段里
        private static bool InRanges(string address, List<string> ranges)
        {
            uint a;
            if (!Net.TryToUint(address, out a)) return false;
            foreach (string r in ranges)
            {
                string[] parts = r.Split('-');
                uint lo, hi;
                if (Net.TryToUint(parts[0], out lo) && Net.TryToUint(parts[parts.Length - 1], out hi) && a >= lo && a <= hi) return true;
            }
            return false;
        }

        private static void Isolate()
        {
            List<string> blocked = IsolatePolicy.BlockedRanges(new List<string>());
            T.Check("不放行任何额外网段时共 8 段", blocked.Count == 8, string.Join(",", blocked.ToArray()));
            T.Check("第一段从 1.0.0.0 开始", blocked[0] == "1.0.0.0-9.255.255.255", blocked[0]);
            T.Check("最后一段到 223.255.255.255", blocked[blocked.Count - 1] == "198.20.0.0-223.255.255.255", blocked[blocked.Count - 1]);
            string[] publicIps = { "1.1.1.1", "8.8.8.8", "223.5.5.5", "198.51.100.5", "198.20.0.1" };
            string[] neverIps = { "10.20.34.56", "192.168.1.1", "172.16.5.5", "127.0.0.1", "169.254.1.1", "100.64.0.1", "224.0.0.1", "255.255.255.255", "0.1.2.3" };
            bool allPublic = true, noneNever = false;
            foreach (string ip in publicIps) if (!InRanges(ip, blocked)) allPublic = false;
            foreach (string ip in neverIps) if (InRanges(ip, blocked)) noneNever = true;
            T.Check("公网地址都在阻断范围内", allPublic);
            T.Check("私网 / 回环 / 链路本地 / 组播永远不阻断", !noneNever);

            // 例外网段：把一段公网地址放行，阻断范围里要相应缺一块
            List<string> excepted = IsolatePolicy.BlockedRanges(new List<string> { "203.0.113.0/24" });
            T.Check("例外网段里的地址不被阻断", !InRanges("203.0.113.5", excepted));
            T.Check("例外网段之外的地址照常阻断", InRanges("203.0.112.1", excepted) && InRanges("203.0.114.1", excepted));
            T.Check("放行一段公网后阻断段数加一", excepted.Count == blocked.Count + 1, excepted.Count.ToString());
            // 相邻的两段放行区合并成一个洞
            List<string> merged = IsolatePolicy.BlockedRanges(new List<string> { "203.0.113.0/25", "203.0.113.128/25" });
            T.Check("相邻的放行网段合并", merged.Count == blocked.Count + 1 && !InRanges("203.0.113.200.1", merged) && InRanges("203.0.114.1", merged));
            // 整个地址空间都放行：什么都不阻断
            T.Check("全部放行时没有阻断段", IsolatePolicy.BlockedRanges(new List<string> { "0.0.0.0/0" }).Count == 0);
            // 非法输入被忽略，不影响其它网段
            T.Check("无效的放行网段被忽略", IsolatePolicy.BlockedRanges(new List<string> { "not-a-cidr" }).Count == blocked.Count);
            // 单个地址（/32）放行
            List<string> one = IsolatePolicy.BlockedRanges(new List<string> { "8.8.8.8/32" });
            T.Check("单个地址放行后紧邻的地址仍被阻断", !InRanges("8.8.8.8", one) && InRanges("8.8.8.7", one) && InRanges("8.8.8.9", one));
            // 例外网段把阻断范围夹到只剩一个地址：写成单个地址，不写成 "起-止"
            List<string> pinch = IsolatePolicy.BlockedRanges(new List<string> { "8.8.8.0/29", "8.8.8.9/32" });
            T.Check("阻断范围只剩一个地址时写成单个地址", pinch.Contains("8.8.8.8") && InRanges("8.8.8.8", pinch) && !InRanges("8.8.8.7", pinch) && !InRanges("8.8.8.9", pinch), string.Join(",", pinch.ToArray()));
            List<string> edge = IsolatePolicy.BlockedRanges(new List<string> { "1.0.0.0/32", "1.0.0.2/32" });
            T.Check("紧挨着天生不阻断网段的单个地址也一样", edge.Contains("1.0.0.1") && edge.Contains("1.0.0.3-9.255.255.255"), string.Join(",", edge.ToArray()));

            string err;
            List<string> list = IsolatePolicy.ParseExceptions("10.0.0.0/8, 203.0.113.0/24;1.2.3.4  10.0.0.0/8", out err);
            T.Check("例外网段：逗号、分号、空格分隔，去重，单个地址按 /32", err == null && list.Count == 3 && list[2] == "1.2.3.4/32", err ?? string.Join(",", list.ToArray()));
            T.Check("例外网段：非法输入给出原因", IsolatePolicy.ParseExceptions("10.0.0.0/8,abc", out err) == null && err != null && err.Contains("abc"), err);
            T.Check("例外网段：空输入没有问题", IsolatePolicy.ParseExceptions("", out err) != null && err == null);
            T.Check("IPv6 只阻断全球单播 2000::/3", IsolatePolicy.PublicV6 == "2000::/3");
        }

        // ---------- TUN ----------

        private static void Tun(string tunDir)
        {
            T.Check("列表拆分：逗号、分号、空格，去重", string.Join("|", TunConfig.SplitList("a, b;c  a").ToArray()) == "a|b|c");
            T.Check("YAML 双引号：反斜杠和引号要转义", TunConfig.Quote("C:\\x \"y\"") == "\"C:\\\\x \\\"y\\\"\"");
            T.Check("YAML 单引号：只转义单引号", TunConfig.SQuote("it's") == "'it''s'");
            T.Check("路径匹配：按所在目录，反斜杠双写，前缀锚定",
                TunConfig.RegexFor(@"C:\Program Files\App\app.exe") == @"(?i)^C:\\Program Files\\App\\", TunConfig.RegexFor(@"C:\Program Files\App\app.exe"));
            T.Check("路径匹配：路径里的逗号写成 \\x2c（规则本身用逗号分隔）", TunConfig.RegexFor(@"D:\Tools\x,y\tool.exe") == @"(?i)^D:\\Tools\\x\x2cy\\");
            T.Check("路径匹配：正则元字符被转义（左右括号都要）", TunConfig.RegexFor(@"D:\App(1)\a.exe") == @"(?i)^D:\\App\(1\)\\", TunConfig.RegexFor(@"D:\App(1)\a.exe"));
            T.Check("路径匹配：已经就是目录的条目原样使用", TunConfig.RegexFor(@"C:\Program Files\App") == @"(?i)^C:\\Program Files\\App\\", TunConfig.RegexFor(@"C:\Program Files\App"));

            string dir = T.Scratch("tuncfg");
            string fake = Path.Combine(dir, @"C:\Program Files\App");
            Directory.CreateDirectory(fake);
            TunConfig.Options o = new TunConfig.Options();
            o.Procs.Add(Path.Combine(fake, "app.exe"));
            o.SocksPort = 1080;
            o.ControllerPort = 17891;
            o.Secret = "s3cret";
            o.LanAlias = "以太网";
            o.Dns.Add("223.5.5.5");
            o.Dns.Add("119.29.29.29");
            o.LocalDnsSuffixes.Add("corp.example");
            string cfg = TunConfig.Build(o).Replace("\r\n", "\n");     // 统一成 LF 再比对
            T.Check("只监听本机回环的控制接口", cfg.Contains("external-controller: 127.0.0.1:17891" + "\n"));
            T.Check("控制接口带口令", cfg.Contains("secret: \"s3cret\"\n"));
            T.Check("不允许局域网设备使用", cfg.Contains("allow-lan: false\n"));
            T.Check("按进程匹配规则（走 QUEQIAO 代理）", cfg.Contains("- 'PROCESS-PATH-REGEX,(?i)^C:\\\\Program Files\\\\App\\\\,QUEQIAO'\n"), cfg);
            T.Check("规则兜底：其余流量直连", cfg.TrimEnd().EndsWith("- MATCH,DIRECT"));
            T.Check("出口是 ssh 的 SOCKS5 动态转发", cfg.Contains("type: socks5\n    server: 127.0.0.1\n    port: 1080\n    udp: false\n"));
            T.Check("DNS 经隧道查询", cfg.Contains("- \"tcp://223.5.5.5#QUEQIAO\"") && cfg.Contains("- \"tcp://119.29.29.29#QUEQIAO\""));
            T.Check("内网域名后缀交给本机 DNS", cfg.Contains("\"+.corp.example\": \"system\"\n"), cfg);
            T.Check("网卡名固定为 QueqiaoTun", cfg.Contains("device: " + TunConfig.Device + "\n"));
            T.Check("指定了内网网卡就不让引擎自己猜出口", cfg.Contains("interface-name: \"以太网\"\n") && cfg.Contains("auto-detect-interface: false\n"));
            o.LanAlias = "";
            T.Check("没有内网网卡时由引擎自动判断出口", TunConfig.Build(o).Replace("\r\n", "\n").Contains("auto-detect-interface: true\n") && !TunConfig.Build(o).Contains("interface-name"));
            T.Check("不生成任何需要联网下载的 GEO 规则", !TunConfig.Build(o).Contains("GEOIP") && !TunConfig.Build(o).Contains("GEOSITE"));
            T.Check("配置里没有用户路径之外的本地代理端口（不额外开 mixed-port）", !TunConfig.Build(o).Contains("mixed-port"));

            // 组件校验：缺失、正确、被改动三种情况
            string baseDir = T.Scratch("tunfiles");
            T.Check("组件缺失：给出原因", TunFiles.Check(baseDir) != null && TunFiles.Check(baseDir).Contains("mihomo.exe"), TunFiles.Check(baseDir));
            if (tunDir == null)
            {
                Console.WriteLine("  (vendor\\tun 不存在，跳过组件哈希与真实引擎校验)");
            }
            else if (!File.Exists(Path.Combine(tunDir, "mihomo.exe")) || !File.Exists(Path.Combine(tunDir, "wintun.dll")))
            {
                T.Check("vendor\\tun 里缺少组件", false, tunDir);
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(baseDir, "bin"));
                File.Copy(Path.Combine(tunDir, "mihomo.exe"), Path.Combine(baseDir, "bin", "mihomo.exe"));
                File.Copy(Path.Combine(tunDir, "wintun.dll"), Path.Combine(baseDir, "bin", "wintun.dll"));
                T.Check("官方组件通过 SHA-256 校验", TunFiles.Check(baseDir) == null, TunFiles.Check(baseDir));
                T.Check("组件状态文字：就绪", TunFiles.Status(baseDir).Contains("组件就绪"), TunFiles.Status(baseDir));
                // 在副本末尾追加一个字节：哈希就不一样了
                using (FileStream fs = new FileStream(Path.Combine(baseDir, "bin", "wintun.dll"), FileMode.Append)) fs.WriteByte(0);
                T.Check("组件被改动：拒绝使用", TunFiles.Check(baseDir) != null && TunFiles.Check(baseDir).Contains("wintun.dll"), TunFiles.Check(baseDir));
                T.Check("组件状态文字：校验不符", TunFiles.Status(baseDir).Contains("校验不符"), TunFiles.Status(baseDir));

                // 真实引擎校验生成的配置（-t 只解析配置，不会创建网卡，也不写文件）
                string file = Path.Combine(T.Scratch("tunreal"), "config.yaml");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, cfg, Cmd.Utf8);
                Cmd.Result t = Cmd.Run(Path.Combine(baseDir, "bin", "mihomo.exe"), "-t -d \"" + Path.GetDirectoryName(file) + "\" -f \"" + file + "\"", 60000, Cmd.Utf8);
                T.Check("官方 mihomo 接受生成的配置（mihomo -t）", t.Ok && t.Output.Contains("test is successful"), t.Output);
                // 坏配置要能被识别出来，否则上一条检查没有意义
                File.WriteAllText(file, cfg.Replace("type: socks5", "type: no-such-type"), Cmd.Utf8);
                Cmd.Result bad = Cmd.Run(Path.Combine(baseDir, "bin", "mihomo.exe"), "-t -d \"" + Path.GetDirectoryName(file) + "\" -f \"" + file + "\"", 60000, Cmd.Utf8);
                T.Check("坏配置会被 mihomo -t 拒绝（对照）", !bad.Ok, bad.Output);
            }
        }

        // ---------- 防火墙规则 ----------

        private static void FirewallRules()
        {
            T.Check("netsh「没有匹配的规则」的两种说法", Firewall.NoRuleMatched("没有与指定标准相匹配的规则。") && Firewall.NoRuleMatched("No rules match the specified criteria."));
            T.Check("有匹配时不算", !Firewall.NoRuleMatched("已更新 1 规则。") && !Firewall.NoRuleMatched("确定。"));

            // 实测的 netsh 行为：匹配不到规则时退出码是 1；匹配到了退出码是 0
            List<string> calls = new List<string>();
            int step = 0;                 // 0 = 规则不存在，1 = 已存在
            Func<string, Cmd.Result> netsh = delegate(string args)
            {
                calls.Add(args);
                if (args.StartsWith("advfirewall firewall set rule"))
                    return step == 0 ? new Cmd.Result { ExitCode = 1, Output = "没有与指定标准相匹配的规则。" } : new Cmd.Result { ExitCode = 0, Output = "已更新 1 规则。" };
                if (args.StartsWith("advfirewall firewall add rule")) { step = 1; return new Cmd.Result { ExitCode = 0, Output = "确定。" }; }
                return new Cmd.Result { ExitCode = 1, Output = "不应执行: " + args };
            };
            string err = Firewall.Upsert(netsh, "Queqiao SSH", "in", "allow", "TCP", "localport=22 remoteip=10.10.10.0/24");
            T.Check("规则不存在（退出码 1 + 没有匹配）：照样新建，成功", err == null && calls.Count == 2 && calls[0].StartsWith("advfirewall firewall set rule") && calls[1].StartsWith("advfirewall firewall add rule"), err ?? string.Join(" | ", calls.ToArray()));
            T.Check("新建的规则带着完整内容", calls[1].Contains("name=\"Queqiao SSH\" dir=in action=allow protocol=TCP localport=22 remoteip=10.10.10.0/24"), calls[1]);

            calls.Clear();
            err = Firewall.Upsert(netsh, "Queqiao SSH", "in", "allow", "TCP", "localport=2222 remoteip=10.10.10.0/24");
            T.Check("规则已存在：只做一次就地更新（不删不加，没有空档）", err == null && calls.Count == 1 && calls[0].StartsWith("advfirewall firewall set rule"), err ?? string.Join(" | ", calls.ToArray()));
            T.Check("就地更新写入新内容", calls[0].Contains("set rule name=\"Queqiao SSH\" new dir=in action=allow protocol=TCP localport=2222 remoteip=10.10.10.0/24"), calls[0]);

            calls.Clear();
            Func<string, Cmd.Result> failing = delegate(string args)
            {
                calls.Add(args);
                return new Cmd.Result { ExitCode = 1, Output = "拒绝访问。" };
            };
            err = Firewall.Upsert(failing, "Queqiao SSH", "in", "allow", "TCP", "localport=22 remoteip=10.10.10.0/24");
            T.Check("更新失败：返回原因，不再新建", err != null && calls.Count == 1 && err.Contains("拒绝访问"), err);

            calls.Clear();
            Func<string, Cmd.Result> timeout = delegate(string args)
            {
                calls.Add(args);
                return new Cmd.Result { ExitCode = -1, TimedOut = true, Output = "[超时]" };
            };
            T.Check("更新超时：返回原因", Firewall.Upsert(timeout, "X", "in", "allow", "TCP", "localport=22") != null && calls.Count == 1);

            // 删除：规则存在、本来就不存在（退出码 1）、真的失败
            bool existed;
            calls.Clear();
            Func<string, Cmd.Result> dele = delegate(string args)
            {
                calls.Add(args);
                if (calls.Count == 1) return new Cmd.Result { ExitCode = 0, Output = "已删除 1 规则。" };
                if (calls.Count == 2) return new Cmd.Result { ExitCode = 1, Output = "没有与指定标准相匹配的规则。" };
                return new Cmd.Result { ExitCode = 1, Output = "拒绝访问。" };
            };
            T.Check("删除：规则存在时删除成功", Firewall.Remove(dele, "X", out existed) == null && existed);
            T.Check("删除：规则本来就不存在也算成功，不当成失败", Firewall.Remove(dele, "X", out existed) == null && !existed);
            T.Check("删除：真的失败时返回原因", Firewall.Remove(dele, "X", out existed) != null && !existed);
        }

        // ---------- 配置文件 ----------

        private static bool Throws(Action a, string fragment)
        {
            try { a(); return false; }
            catch (Exception ex) { return ex.Message.Contains(fragment); }
        }

        private static int CountRulesLines(string text)
        {
            int n = 0;
            foreach (string l in text.Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                if (l.Trim().StartsWith("rules=", StringComparison.OrdinalIgnoreCase)) n++;
            return n;
        }

        private static void ConfigFiles()
        {
            string dir = T.Scratch("cfg");
            string ini = Path.Combine(dir, "queqiao-a.ini");

            // K4：ini 里读不懂的规则行不能悄悄丢掉（defver=2：这份配置已经见过当前的内置规则，不要触发自动补齐）
            File.WriteAllText(ini, "server=10.10.10.1\ndefver=2\nrules=api.deepseek.com,127.0.0.2,443,443;broken;line,127.0.0.4,abc,443\nzcode=D:\\Apps\\ZCode.exe\n", Cmd.Utf8);
            AppCfg.LoadFrom(ini);
            T.Check("读不懂的规则行有提示（两条）", AppCfg.Warnings.Count == 2 && AppCfg.Warnings[0].Contains("第 2 条") && Join(AppCfg.Warnings).Contains("第 3 条"), Join(AppCfg.Warnings));
            T.Check("能读懂的规则照常载入", AppCfg.Rules.Count == 1 && AppCfg.Rules[0].Host == "api.deepseek.com");
            T.Check("内置规则带有说明文字", AppCfg.Rules[0].Note.Contains("DeepSeek"), AppCfg.Rules[0].Note);
            T.Check("1.0 的 zcode= 仍然认得", AppCfg.LaunchPath == @"D:\Apps\ZCode.exe", AppCfg.LaunchPath);

            // 内置的常用 AI 服务规则：新装时默认全有
            List<Rule> defaults = BuiltinRules.Defaults();
            HashSet<string> hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase), ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool all443 = true, allNoted = true, valid = true;
            foreach (Rule r in defaults)
            {
                hosts.Add(r.Host); ips.Add(r.LocalIp);
                if (r.LocalPort != 443 || r.RemotePort != 443) all443 = false;
                if (r.Note.Length == 0) allNoted = false;
                try { RuleTable.Parse(r.Host, r.LocalIp, r.LocalPort.ToString(), r.RemotePort.ToString()); } catch (Exception) { valid = false; }
            }
            T.Check("内置规则共 24 条，主机名和回环地址都不重复", defaults.Count == 24 && hosts.Count == 24 && ips.Count == 24, defaults.Count + " 条");
            T.Check("内置规则全部是 443 端口、带说明、能通过校验", all443 && allNoted && valid);
            T.Check("内置规则里有 DeepSeek、GLM、Z.ai、Kimi、通义千问、Claude、OpenAI、Gemini",
                hosts.Contains("api.deepseek.com") && hosts.Contains("open.bigmodel.cn") && hosts.Contains("api.z.ai") && hosts.Contains("api.kimi.com")
                && hosts.Contains("dashscope.aliyuncs.com") && hosts.Contains("api.anthropic.com") && hosts.Contains("api.openai.com") && hosts.Contains("generativelanguage.googleapis.com"));
            RuleTable.ValidateAll(defaults);
            T.Check("内置规则整表通过校验", true);
            string noIni = Path.Combine(dir, "no-such.ini");
            AppCfg.LoadFrom(noIni);
            T.Check("没有配置文件时用全部内置规则", AppCfg.Rules.Count == 24);

            // 从 1.0 升级：旧配置只有三条规则，启动时把缺的内置规则补上（只加不删），并记下版本，下次不再动
            string old = Path.Combine(dir, "old.ini");
            File.WriteAllText(old, "# 我自己的注释\r\nserver=10.10.10.1\r\nfoo=bar\r\nrules=api.deepseek.com,127.0.0.2,443,443;zcode.z.ai,127.0.0.3,443,443;my.corp.example,127.0.0.4,443,443\r\n", Cmd.Utf8);
            AppCfg.LoadFrom(old);
            int merged = AppCfg.Rules.Count;
            T.Check("旧配置被补齐到 24 条内置规则 + 用户自己的规则", merged == 25 && Join(AppCfg.Warnings).Contains("已自动补充"), merged + " 条 / " + Join(AppCfg.Warnings));
            T.Check("旧配置里用户自己的规则原样保留", AppCfg.Rules.Exists(delegate(Rule r) { return r.Host == "my.corp.example" && r.LocalIp == "127.0.0.4"; }));
            T.Check("回环地址被用户的规则占着时，内置规则换一个空位",
                AppCfg.Rules.Exists(delegate(Rule r) { return r.Host == "cdn-zcode.z.ai" && r.LocalIp != "127.0.0.4"; }) && AppCfg.Rules.Exists(delegate(Rule r) { return r.Host == "cdn-zcode.z.ai" && Net.IsIpv4Loopback(System.Net.IPAddress.Parse(r.LocalIp)); }));
            List<string> ipsAfter = new List<string>();
            foreach (Rule r in AppCfg.Rules) ipsAfter.Add(r.LocalIp);
            T.Check("补齐之后回环地址仍然不重复", new HashSet<string>(ipsAfter).Count == ipsAfter.Count);
            string saved = File.ReadAllText(old);
            T.Check("补齐结果写回了配置文件，并记下内置规则版本", saved.Contains("defver=" + AppCfg.DefaultsVersion) && saved.Contains("my.corp.example,127.0.0.4,443,443"));
            T.Check("写回时只换 rules= 行、补 defver=：注释和用户手工加的键原样保留", saved.Contains("# 我自己的注释") && saved.Contains("foo=bar") && CountRulesLines(saved) == 1 && CountOf(saved, "defver=") == 1, saved);
            AppCfg.LoadFrom(old);
            T.Check("下次启动不再重复补齐，也不再提示", AppCfg.Rules.Count == 25 && Join(AppCfg.Warnings).Length == 0, Join(AppCfg.Warnings));
            // 用户删掉一条内置规则后保存：不会被再次加回来
            AppCfg.Rules.RemoveAll(delegate(Rule r) { return r.Host == "api.x.ai"; });
            AppCfg.SaveTo(old);
            AppCfg.LoadFrom(old);
            T.Check("用户删掉的内置规则不会被加回来", AppCfg.Rules.Count == 24 && !AppCfg.Rules.Exists(delegate(Rule r) { return r.Host == "api.x.ai"; }));
            T.Check("保存时写入内置规则版本", File.ReadAllText(old).Contains("defver=" + AppCfg.DefaultsVersion));

            // K3：配置写不进去要报错。把 ini 的路径指到一个同名目录上，写入必然失败
            string blocked = Path.Combine(dir, "blocked.ini");
            Directory.CreateDirectory(blocked);
            T.Check("写不进去时返回原因，不抛异常", AppCfg.SaveTo(blocked) != null && AppCfg.SaveTo(blocked).Contains("配置保存失败"), "no error");
            string ok = Path.Combine(dir, "ok.ini");
            T.Check("写得进去时返回成功", AppCfg.SaveTo(ok) == null && File.ReadAllText(ok).Contains("keephosts=1") && File.ReadAllText(ok).Contains("launch=D:\\Apps\\ZCode.exe"));

            string bini = Path.Combine(dir, "queqiao-b.ini");
            File.WriteAllText(bini, "ip=10.10.10.1\nprefix=24\nport=abc\n", Cmd.Utf8);
            BCfg.ResetForTest();
            BCfg.LoadFrom(bini);
            T.Check("B 端：无效的端口被拒绝并记下原因", BCfg.Port == 22 && BCfg.Warnings.Count == 1 && BCfg.Warnings[0].Contains("port=abc"), Join(BCfg.Warnings));
            BCfg.Port = 2222;
            File.WriteAllText(bini, "ip=10.10.10.1\nprefix=24\nport=2222\n", Cmd.Utf8);
            BCfg.ResetForTest();
            BCfg.LoadFrom(bini);
            T.Check("B 端：端口从配置读回", BCfg.Port == 2222, BCfg.Port.ToString());
            string bok = Path.Combine(dir, "b-ok.ini");
            T.Check("B 端：端口写进配置", BCfg.SaveTo(bok) == null && File.ReadAllText(bok).Contains("port=2222"));
            T.Check("B 端：写不进去时返回原因", BCfg.SaveTo(blocked) != null);
        }

        private static string Join(List<string> items) { return string.Join(" / ", items.ToArray()); }

        // ---------- sshd 配置里的端口 ----------

        private static void SshdPort(string openssh)
        {
            // 文本层面
            string a = SshdConfig.Build("", "10.10.10.1", 22);
            string b = SshdConfig.Build("", "10.10.10.1", 2222);
            T.Check("端口 22：与 1.0 的配置逐字相同（不写 Port 指令）", a == SshdConfig.Build("", "10.10.10.1") && !a.Contains("\nPort ") && b.Contains("\nPort 2222\n"));
            T.Check("端口 22 的配置就是 1.0 的那一份", a == "# >>> Queqiao (auto managed, do not edit) >>>\nListenAddress 10.10.10.1\nPubkeyAuthentication yes\n\nMatch Group administrators\n       AuthorizedKeysFile __PROGRAMDATA__/ssh/administrators_authorized_keys\n       AllowTcpForwarding yes\n# <<< Queqiao <<<\n", a);
            T.Check("端口可配：幂等", SshdConfig.Build(b, "10.10.10.1", 2222) == b);
            T.Check("从 2222 改回 22：旧的 Port 指令被摘掉", SshdConfig.Build(b, "10.10.10.1", 22) == a);
            string user = "# mine\nPort 2222\nListenAddress 0.0.0.0\nMatch User alice\n    AllowTcpForwarding no\n";
            string taken = SshdConfig.Build(user, "10.10.10.1", 22);
            T.Check("接管用户的全局 Port：不会同时监听两个端口", !taken.Replace("ListenAddress", "").Contains("Port 2222") && taken.Contains("Match User alice"), taken);
            T.Check("用户内容保留、生成的配置幂等", SshdConfig.Build(taken, "10.10.10.1", 22) == taken);
            T.Check("结束标记丢失时，Port 行被认作自己的残留", SshdConfig.Build(b.Replace("# <<< Queqiao <<<\n", ""), "10.10.10.1", 2222) == b);

            if (openssh == null || !File.Exists(Path.Combine(openssh, "sshd.exe")))
            {
                Console.WriteLine("  (未提供 OpenSSH 目录，跳过真实 sshd 校验)");
                return;
            }
            string dir = T.Scratch("sshdport");
            string key = Path.Combine(dir, "host_key");
            Cmd.Run(Path.Combine(openssh, "ssh-keygen.exe"), "-q -t ed25519 -N \"\" -f \"" + key + "\"", 20000, Cmd.Utf8);
            string def = File.ReadAllText(Path.Combine(openssh, "sshd_config_default"));
            string file = Path.Combine(dir, "check.conf");
            Cmd.Result r2222 = SshdT(openssh, file, key, SshdConfig.Build(def, "10.10.10.1", 2222));
            T.Check("真实 sshd：端口 2222 的配置有效，监听 10.10.10.1:2222", r2222.Ok && HasLine(r2222.Output, "port 2222") && HasLine(r2222.Output, "listenaddress 10.10.10.1:2222"), r2222.Output);
            Cmd.Result r22 = SshdT(openssh, file, key, SshdConfig.Build(def, "10.10.10.1", 22));
            T.Check("真实 sshd：端口 22 时监听 10.10.10.1:22，且只有这一个端口", r22.Ok && HasLine(r22.Output, "port 22") && CountOf("\n" + r22.Output.Replace("\r", ""), "\nport ") == 1 && HasLine(r22.Output, "listenaddress 10.10.10.1:22"), r22.Output);
            Cmd.Result rtaken = SshdT(openssh, file, key, SshdConfig.Build(user, "10.10.10.1", 2222));
            T.Check("真实 sshd：接管了用户的全局 Port 之后只监听一个端口", rtaken.Ok && HasLine(rtaken.Output, "port 2222") && CountOf("\n" + rtaken.Output.Replace("\r", ""), "\nport ") == 1, rtaken.Output);
        }

        private static Cmd.Result SshdT(string openssh, string file, string key, string config)
        {
            File.WriteAllText(file, config, Cmd.Utf8);
            return Cmd.Run(Path.Combine(openssh, "sshd.exe"), "-T -f \"" + file + "\" -h \"" + key + "\"", 20000, Cmd.Utf8);
        }

        private static bool HasLine(string output, string line)
        {
            return ("\n" + output.Replace("\r", "")).Contains("\n" + line + "\n");
        }

        private static int CountOf(string text, string part)
        {
            int n = 0;
            for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
            return n;
        }

        // ---------- 角色选择 ----------

        private static Button FindButton(Control parent, string text)
        {
            foreach (Control c in parent.Controls)
            {
                Button b = c as Button;
                if (b != null && b.Text == text) return b;
                b = FindButton(c, text);
                if (b != null) return b;
            }
            return null;
        }

        private static void Role()
        {
            RolePrefs.Save("A");
            T.Check("记住的角色能读回", RolePrefs.Load() == "A", RolePrefs.Load());
            RolePrefs.Save("B");
            T.Check("角色 B 能读回", RolePrefs.Load() == "B");
            RolePrefs.Save("");
            T.Check("清空后不再有记录", RolePrefs.Load() == null);
            RolePrefs.Save("x");
            T.Check("无效记录按没有处理", RolePrefs.Load() == null);
            RolePrefs.Save("");

            Theme.Simulate = true;
            Theme.SetFactor(1f);
            RoleForm rf = new RoleForm();
            T.ShowHidden(rf);
            T.Check("角色窗口只有两个角色按钮", FindButton(rf, "以 A 机运行（操作机）") != null && FindButton(rf, "以 B 机运行（出口机）") != null
                && FindButton(rf, "以 B 机运行（出口机）") != FindButton(rf, "以 A 机运行（操作机）"));
            FindButton(rf, "以 B 机运行（出口机）").PerformClick();
            T.Check("选 B：返回 B 并关闭窗口", rf.Role == "B" && rf.DialogResult == DialogResult.OK && !rf.Visible, rf.Role);
            rf.Dispose();

            RoleForm ra = new RoleForm();
            T.ShowHidden(ra);
            FindButton(ra, "以 A 机运行（操作机）").PerformClick();
            T.Check("选 A：返回 A", ra.Role == "A" && ra.DialogResult == DialogResult.OK, ra.Role);
            ra.Dispose();

            // 版本号：程序里显示的、发行包文件名用的，都是 AssemblyInfo 里的 AssemblyFileVersion
            T.Check("版本号来自 AssemblyFileVersion", AppInfo.Version == "1.01", AppInfo.Version);
        }

        // ---------- 按显示器 DPI ----------

        private static uint MonitorDpi(Screen s)
        {
            uint x, y;
            Point center = new Point(s.WorkingArea.X + s.WorkingArea.Width / 2, s.WorkingArea.Y + s.WorkingArea.Height / 2);
            IntPtr mon = MonitorFromPoint(center, 2);     // MONITOR_DEFAULTTONEAREST
            if (mon == IntPtr.Zero || GetDpiForMonitor(mon, 0, out x, out y) != 0) return 0;
            return x;
        }

        private static QueqiaoA.MainForm NewA()
        {
            FakeShell.Reset();
            QueqiaoA.MainForm.Shell = FakeShell.Run;
            AppCfg.AutoNic = false;
            AppCfg.Isolate = false;
            AppCfg.Tun = false;
            AppCfg.Socks = false;
            AppCfg.NicAlias = "USB 千兆网卡";
            QueqiaoA.MainForm f = new QueqiaoA.MainForm();
            T.ShowHidden(f);
            ((NotifyIcon)T.Get(f, "tray")).Visible = false;
            return f;
        }

        private static void SendDpi(Form f, int dpi, double scale)
        {
            RECT r = new RECT();
            r.Left = f.Left;
            r.Top = f.Top;
            r.Right = f.Left + (int)(f.Width * scale);
            r.Bottom = f.Top + (int)(f.Height * scale);
            SendMessage(f.Handle, WmDpiChanged, (IntPtr)(dpi | (dpi << 16)), ref r);
            T.Pump(150);
        }

        private static void Dpi()
        {
            Nics.Provider = delegate
            {
                List<NicItem> l = new List<NicItem>();
                NicItem lan = new NicItem("以太网", "Intel(R) Ethernet Connection (7) I219-V");
                lan.Up = true; lan.Wired = true; lan.IPv4.Add("10.20.34.56"); lan.Prefix.Add(22); lan.Gateways.Add("10.20.32.1"); lan.Dns.Add("10.20.32.10");
                l.Add(lan);
                NicItem usb = new NicItem("USB 千兆网卡", "Realtek USB Gigabit Ethernet");
                usb.Up = true; usb.Wired = true; usb.IPv4.Add("10.10.10.2"); usb.Prefix.Add(24);
                l.Add(usb);
                return l;
            };

            // 1) 模拟：窗口收到 DPI 变化通知后，所有控件按新比例重新排版
            Theme.Simulate = true;
            ShellForm.WorkingAreaOverride = null;
            Theme.SetFactor(1f);
            QueqiaoA.MainForm f = NewA();
            Button start = (Button)T.Get(f, "btnStart");
            DataGridView grid = (DataGridView)T.Get(f, "grid");
            int startW = start.Width, gridW = grid.Width;
            T.Check("100%：按钮按设计尺寸", startW == 136, startW.ToString());
            T.Check("100%：内容区不小于设计最小尺寸；可滚动范围恒等于设计最小尺寸", f.ClientSize.Width >= 976 && f.AutoScrollMinSize.Width == 976 && f.AutoScrollMinSize.Height == 656,
                f.ClientSize.Width + "x" + f.ClientSize.Height + " min " + f.AutoScrollMinSize.Width + "x" + f.AutoScrollMinSize.Height);
            T.Check("100%：没有滚动条", !f.VerticalScroll.Visible && !f.HorizontalScroll.Visible);

            SendDpi(f, 144, 1.5);
            T.Check("150%：缩放比例更新为 1.5", Math.Abs(Theme.Factor - 1.5f) < 0.01f && Math.Abs(f.Dpi - 144f) < 0.5f, Theme.Factor.ToString() + " / " + f.Dpi);
            T.Check("150%：按钮宽度 ×1.5", start.Width == 204, start.Width.ToString());
            T.Check("150%：规则表宽度 ×1.5", grid.Width == (int)(gridW * 1.5), grid.Width.ToString());
            T.Check("150%：字体随之放大", Math.Abs(start.Font.Size - 10.5f * 1.5f) < 0.3f, start.Font.Size.ToString());
            T.Check("150%：客户区按比例放大", Math.Abs(f.ClientSize.Width - 1216 * 1.5) <= 2 && Math.Abs(f.ClientSize.Height - 696 * 1.5) <= 2, f.ClientSize.Width + "x" + f.ClientSize.Height);
            T.Check("150%：最小尺寸随之更新（设计最小尺寸 + 实测的边框）",
                f.MinimumSize.Width == 1464 + (f.Width - f.ClientSize.Width) && f.MinimumSize.Height == (int)Math.Round(656 * 1.5) + (f.Height - f.ClientSize.Height),
                f.MinimumSize.Width + "x" + f.MinimumSize.Height + " frame " + (f.Width - f.ClientSize.Width) + "x" + (f.Height - f.ClientSize.Height));
            T.Check("150%：没有滚动条", !f.VerticalScroll.Visible && !f.HorizontalScroll.Visible);

            SendDpi(f, 96, 1.0 / 1.5);
            T.Check("回到 100%：窗口缩得回去，缩放比例和控件尺寸恢复", Math.Abs(Theme.Factor - 1f) < 0.01f && start.Width == startW && Math.Abs(grid.Width - gridW) <= 3
                && Math.Abs(f.ClientSize.Width - 1216) <= 2 && Math.Abs(f.ClientSize.Height - 696) <= 2 && !f.VerticalScroll.Visible && !f.HorizontalScroll.Visible,
                Theme.Factor.ToString() + " / btn " + start.Width + " / grid " + grid.Width + " / client " + f.ClientSize.Width + "x" + f.ClientSize.Height);
            T.Check("回到 100%：最小尺寸跟着缩回", f.MinimumSize.Width == 976 + (f.Width - f.ClientSize.Width), f.MinimumSize.Width + "x" + f.MinimumSize.Height);
            T.Set(f, "exiting", true);
            f.Close();

            // 2) 小屏幕：窗口超过工作区时收进去，用滚动条看全
            ShellForm.WorkingAreaOverride = new Rectangle(0, 0, 800, 600);
            Theme.SetFactor(1.5f);
            QueqiaoA.MainForm small = NewA();
            T.Check("小屏幕：窗口不超过工作区", small.Width <= 800 && small.Height <= 600, small.Width + "x" + small.Height);
            T.Check("小屏幕：内容比窗口大时出现纵向滚动条", small.AutoScrollMinSize.Height > small.ClientSize.Height && small.VerticalScroll.Visible,
                small.AutoScrollMinSize.Height + " / " + small.ClientSize.Height);
            T.Check("小屏幕：内容按完整尺寸排好了，滚动就能看全", ((DataGridView)T.Get(small, "grid")).Bottom <= small.AutoScrollMinSize.Height);
            T.Set(small, "exiting", true);
            small.Close();
            ShellForm.WorkingAreaOverride = null;

            // 3) 真实：这台机器若有两块 DPI 不同的显示器，把窗口挪过去，系统会发来真正的 WM_DPICHANGED
            Theme.Simulate = false;
            Theme.SetFactor(1f);
            QueqiaoA.MainForm real = NewA();
            uint here = MonitorDpi(Screen.FromHandle(real.Handle));
            T.Check("真实 DPI：窗体按所在显示器的 DPI 定比例", here > 0 && Math.Abs(real.Dpi - here) < 0.5f && Math.Abs(Theme.Factor * 96f - here) < 1f,
                "form " + real.Dpi + " monitor " + here + " factor " + Theme.Factor);
            T.Check("真实 DPI：控件宽度与比例一致", ((Button)T.Get(real, "btnStart")).Width == (int)Math.Round(136 * Theme.Factor),
                ((Button)T.Get(real, "btnStart")).Width.ToString());
            Screen other = null;
            foreach (Screen s in Screen.AllScreens)
                if (Math.Abs(MonitorDpi(s) - here) >= 12) { other = s; break; }
            if (other == null)
            {
                Console.WriteLine("  (这台机器的各显示器 DPI 相同，无法实测跨显示器切换；上面第 1 组用模拟消息覆盖了同一条代码路径)");
            }
            else
            {
                uint there = MonitorDpi(other);
                real.Location = new Point(other.WorkingArea.X + 40, other.WorkingArea.Y + 40);
                bool moved = T.PumpUntil(delegate { return Math.Abs(real.Dpi - there) < 0.5f; }, 6000);
                T.Check("真实 DPI：窗口拖到另一块显示器后按新 DPI 重排", moved && Math.Abs(Theme.Factor * 96f - there) < 1f
                    && ((Button)T.Get(real, "btnStart")).Width == (int)Math.Round(136 * Theme.Factor),
                    "form " + real.Dpi + " monitor " + there + " factor " + Theme.Factor + " btn " + ((Button)T.Get(real, "btnStart")).Width);
            }
            T.Set(real, "exiting", true);
            real.Close();
            Theme.Simulate = true;
            Theme.SetFactor(1f);
        }
    }
}
