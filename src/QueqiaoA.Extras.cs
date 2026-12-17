using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Queqiao;

namespace QueqiaoA
{
    // A 端主窗口的附加能力：启动时自动配置网卡、外网隔离、TUN 进程模式、活动连接统计
    internal partial class MainForm
    {
        // ---------- 启动时自动配置隧道网卡 ----------

        // 返回 null 表示网卡已就绪；否则是原因（启动隧道随之中止）。调用方在后台线程
        private string EnsureTunnelNic()
        {
            string alias = AppCfg.NicAlias;
            // 网卡只是"列表里随手选中的第一项"时不动它：自动改一块正在用的网卡的地址太危险
            if (alias.Length == 0 || nicAutoPicked)
                return "还没有选定连接 B 的那块网卡。请在「连接配置」的「私有链路网卡」里选中它，再启动隧道。";
            int prefix;
            string ip;
            try { ip = RuleTable.ValidateLinkIp(AppCfg.LocalIp, out prefix, AppCfg.Prefix.ToString(), "私有链路"); }
            catch (Exception ex) { return ex.Message; }
            NicItem it = Nics.Find(alias);
            if (it == null) return "找不到所选的网卡 " + alias + "（可能被拔掉或禁用了）。请刷新网卡列表后重试。";
            // 网卡上已有别处来的地址：多半是正在承担网络的网卡，拒绝自动覆盖
            string foreign = ForeignAddresses(it, ip, prefix);
            if (foreign.Length > 0)
                return "所选网卡 " + alias + " 上已有其它网段的地址（" + foreign + "），为避免破坏现有网络，没有自动修改它。\r\n如果它确实是连接 B 的网卡，请先点「应用 IP」手动设置，再启动隧道。";
            if (it.IPv4.Contains(ip)) return null;
            Cmd.Result r = Sh("netsh", string.Format("interface ipv4 set address name=\"{0}\" static {1} {2}", alias, ip, Net.PrefixToMask(prefix)), 20000);
            if (!r.Ok) return "自动配置网卡 " + alias + " 失败：" + r.Output;
            Log("已自动把网卡 " + alias + " 配成 " + ip + "/" + prefix + "。");
            Thread.Sleep(500);      // 地址刚生效时连接偶尔会失败，稍等一下
            return null;
        }

        // ---------- 外网隔离 ----------

        internal class IsolatePlan
        {
            public string NicAlias, IpText, Error;
            public List<string> LocalIps = new List<string>();      // 规则限定在这块网卡的这些地址上
            public List<string> LocalV6 = new List<string>();
            public List<string> BlockedV4 = new List<string>();     // 要阻断的公网地址段
            public List<string> Allowed = new List<string>();       // 计算时放行的地址段（写进日志，便于排查）
        }

        private volatile bool isolationOn;
        private string isolationKey = "";      // 上次应用时的参数，变了才重新应用
        private int isolateBusy;

        private Func<string, Cmd.Result> Netsh { get { return delegate(string args) { return Sh("netsh", args, 20000); }; } }

        // 界面上勾选 / 取消「阻断公网」
        private void OnIsolateToggled()
        {
            if (!tunnelOn) return;
            Thread t = new Thread(new ThreadStart(delegate
            {
                if (AppCfg.Isolate) ApplyIsolation(true);
                else { RemoveIsolation(); Log("已取消外网隔离，规则已移除。"); }
            }));
            t.IsBackground = true;
            t.Start();
        }

        // 算出隔离规则的内容：阻断哪些地址、限定在哪块网卡上
        internal IsolatePlan PlanIsolation()
        {
            IsolatePlan p = new IsolatePlan();
            string err;
            List<string> extra = IsolatePolicy.ParseExceptions(AppCfg.IsolateExcept, out err);
            if (err != null) { p.Error = err; return p; }
            NicItem lan = Nics.Find(AppCfg.LanAlias);
            if (lan == null)
            {
                p.Error = "没有选定内网网卡，外网隔离没有启用。请在「连接配置」的「内网网卡」里选中它，或点「自动识别」。";
                return p;
            }
            // 放行：例外网段、本机所有网卡自己的地址、内网网卡的子网 / 网关 / DNS、隧道网段、当前远程管理会话的对端
            List<string> allowed = new List<string>(extra);
            foreach (NicItem n in Nics.All())
                foreach (string ip in n.IPv4) allowed.Add(ip + "/32");
            for (int i = 0; i < lan.IPv4.Count; i++) allowed.Add(Net.Subnet(lan.IPv4[i], lan.Prefix[i]));
            foreach (string g in lan.Gateways) allowed.Add(g + "/32");
            foreach (string d in lan.Dns) allowed.Add(d + "/32");
            allowed.Add(Net.Subnet(AppCfg.LocalIp, AppCfg.Prefix));
            foreach (string remote in RemoteAdminPeers()) allowed.Add(remote + "/32");
            p.Allowed = allowed;
            p.LocalIps = lan.IPv4;
            p.LocalV6 = lan.IPv6Global;
            p.BlockedV4 = IsolatePolicy.BlockedRanges(allowed);
            p.NicAlias = lan.Alias;
            p.IpText = string.Join(",", lan.IPv4.ToArray());
            return p;
        }

        // 正连着这台机器的远程管理会话（远程桌面、VNC、SSH）的对端地址。隔离规则放行它们，免得把管理者自己关在门外
        private static List<string> RemoteAdminPeers()
        {
            List<string> peers = new List<string>();
            try
            {
                foreach (TcpConnectionInformation c in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
                {
                    if (c.State != TcpState.Established) continue;
                    int port = c.LocalEndPoint.Port;
                    if (port != 3389 && port != 3390 && port != 5900 && port != 5901 && port != 22) continue;
                    string ip = c.RemoteEndPoint.Address.ToString();
                    if (!peers.Contains(ip)) peers.Add(ip);
                }
            }
            catch { }
            return peers;
        }

        // 应用外网隔离。调用方在后台线程。notify = true 时失败会弹窗（用户刚在界面上勾选的那一次）
        private void ApplyIsolation(bool notify)
        {
            if (Interlocked.CompareExchange(ref isolateBusy, 1, 0) != 0) return;
            try
            {
                IsolatePlan plan;
                string err = ApplyIsolationNow(out plan);
                if (err == null) return;
                Log("外网隔离没有生效：" + err);
                Ui(delegate { UpdateStatus("隧道运行中，但外网隔离没有生效", Color.DarkOrange); });
                if (notify) Ui(delegate { Msg.Warn(err, Caption); });
            }
            finally { Interlocked.Exchange(ref isolateBusy, 0); }
        }

        private string ApplyIsolationNow(out IsolatePlan plan)
        {
            RemoveIsolation();      // 先撤掉上一轮的，再按当前情况重写
            plan = PlanIsolation();
            if (plan.Error != null) return plan.Error;
            if (plan.LocalIps.Count == 0) return "内网网卡 " + plan.NicAlias + " 没有 IPv4 地址，外网隔离没有启用。";
            string local = IsolatePolicy.Join(plan.LocalIps);
            string remote = IsolatePolicy.Join(plan.BlockedV4);
            Func<string, Cmd.Result> netsh = Netsh;
            string err = Firewall.Upsert(netsh, IsolatePolicy.RuleTcp, "out", "block", "TCP", "remoteip=" + remote + " localip=" + local);
            if (err == null) err = Firewall.Upsert(netsh, IsolatePolicy.RuleUdp, "out", "block", "UDP", "remoteip=" + remote + " localip=" + local);
            if (err == null && plan.LocalV6.Count > 0)
            {
                string v6 = "remoteip=" + IsolatePolicy.PublicV6 + " localip=" + IsolatePolicy.Join(plan.LocalV6);
                err = Firewall.Upsert(netsh, IsolatePolicy.RuleTcp6, "out", "block", "TCP", v6);
                if (err == null) err = Firewall.Upsert(netsh, IsolatePolicy.RuleUdp6, "out", "block", "UDP", v6);
            }
            if (err != null)
            {
                RemoveIsolation();
                return err;
            }
            isolationOn = true;
            isolationKey = plan.IpText + "|" + AppCfg.IsolateExcept;
            Log("外网隔离已生效：阻断经 " + plan.NicAlias + "（" + plan.IpText + "）直接访问公网，共 " + plan.BlockedV4.Count + " 个地址段。内网、网关、DNS、隧道和当前的远程管理会话不受影响；打不开的内网地址请加进「例外网段」。");
            return null;
        }

        // 撤掉外网隔离规则。返回 true 表示之前确实是开着的（或留下了残留规则）
        private bool RemoveIsolation()
        {
            bool was = isolationOn;
            isolationOn = false;
            isolationKey = "";
            Func<string, Cmd.Result> netsh = Netsh;
            bool any = false;
            foreach (string name in IsolatePolicy.AllRules)
            {
                bool existed;
                string err = Firewall.Remove(netsh, name, out existed);
                if (err != null) Log(err);
                if (existed) any = true;
            }
            if (was || any) Log("外网隔离规则已移除。");
            return was || any;
        }

        // 守护：内网网卡的地址变了（DHCP 换地址、换网线），或用户改了例外网段，规则要跟着重算。调用方在后台线程
        private void GuardIsolation()
        {
            if (!isolationOn) return;
            IsolatePlan p = PlanIsolation();
            if (p.IpText + "|" + AppCfg.IsolateExcept == isolationKey) return;
            Log("内网网卡的地址或例外网段变了，正在刷新外网隔离规则…");
            ApplyIsolation(false);
        }

        // 上次异常退出（被强制结束、断电）可能留下隔离规则，或 TUN 网卡上的路由：启动时在后台清掉
        private void CleanResidue()
        {
            Thread t = new Thread(delegate()
            {
                try
                {
                    bool residue = RemoveIsolation();
                    if (Nics.Find(TunConfig.Device) != null)
                    {
                        Log("发现上次残留的 TUN 网卡 " + TunConfig.Device + "，正在清理它上面的路由和 DNS…");
                        CleanupTunRoutes();
                        residue = true;
                    }
                    if (residue) Log("上次运行留下的残留已清理。");
                }
                catch (Exception ex) { Log("清理上次运行的残留失败: " + ex.Message); }
            });
            t.IsBackground = true;
            t.Start();
        }

        // ---------- TUN 进程模式 ----------

        private readonly object tunLock = new object();
        private Process tunProc;                    // 只在 tunLock 内读写。只动自己起的这个进程，绝不按名字去杀 mihomo：机器上可能还跑着用户自己的代理内核
        private volatile bool tunOn;
        private int tunCtlPort, tunBusy, tunRestarts, statsBusy;
        private string tunSecret = "";
        private DateTime nextTunRetry = DateTime.MinValue;
        private DateTime tunStoppedAt = DateTime.MinValue;   // 上一个引擎结束的时刻：它的网卡要过一两秒才被系统拆掉
        private long lastUp = -1, lastDown = -1;
        private DateTime lastSample = DateTime.MinValue;

        internal static int TunSettleMs = 3000;              // 引擎结束后至少隔这么久再启动下一个（测试时可调短）
        internal static int TunAdapterWaitMs = 40000;        // 等虚拟网卡出现的最长时间（测试时可调短）
        // 启动 TUN 引擎进程。测试时换成不起真实引擎的假实现
        internal static Func<string, string, DataReceivedEventHandler, Encoding, Process> TunLauncher = Cmd.Start;

        private string TunDir { get { return Path.Combine(AppInfo.Dir, "tun-data"); } }
        private string TunConfigPath { get { return Path.Combine(AppInfo.Dir, "queqiao-tun.yaml"); } }

        // 启动 TUN 引擎。调用方在后台线程。返回 false 表示没能启动（不影响隧道本身）。
        // 失败分两种：下次也不会成功的（组件缺失、引擎拒绝这份配置）不再自动重试；其余的由看门狗隔一段时间再试
        private bool StartTun()
        {
            string bad = TunFiles.Check(AppInfo.Dir);
            if (bad != null) { Log("TUN 进程模式不可用：" + bad); nextTunRetry = DateTime.MaxValue; return false; }
            if (AppCfg.TunProcs.Count == 0) { Log("TUN 进程模式已启用，但进程列表是空的，已跳过。"); nextTunRetry = DateTime.MaxValue; return false; }
            List<string> dns = TunConfig.SplitList(AppCfg.TunDns);
            if (dns.Count == 0) { Log("TUN 的上游 DNS 为空，已跳过。"); nextTunRetry = DateTime.MaxValue; return false; }
            try
            {
                // 上一个引擎刚结束时，它的 QueqiaoTun 网卡要过一两秒才被系统拆掉。赶在这之前校验配置或启动新引擎，都会碰上
                // 那块正在消失的网卡：旧网卡要多等十几秒才拆完，新网卡跟着出不来。先把这个空档等过去
                double since = (DateTime.Now - tunStoppedAt).TotalMilliseconds;
                if (tunStoppedAt != DateTime.MinValue && since < TunSettleMs) Thread.Sleep(TunSettleMs - (int)since);
                Directory.CreateDirectory(TunDir);
                tunCtlPort = Net.FreeLoopbackPort();
                if (tunCtlPort <= 0) tunCtlPort = 17891;
                tunSecret = Guid.NewGuid().ToString("N");
                TunConfig.Options o = new TunConfig.Options();
                o.Procs = AppCfg.TunProcs;
                o.SocksPort = activeSocksPort > 0 ? activeSocksPort : AppCfg.SocksPort;
                o.ControllerPort = tunCtlPort;
                o.Secret = tunSecret;
                o.LanAlias = AppCfg.LanAlias;
                o.Dns = dns;
                o.LocalDnsSuffixes = TunConfig.SplitList(AppCfg.TunLocalDns);
                File.WriteAllText(TunConfigPath, TunConfig.Build(o), new UTF8Encoding(false));
                string exe = TunFiles.MihomoPath(AppInfo.Dir);

                // 先让引擎校验配置（校验不会创建网卡），不通过就带着引擎自己的报错放弃
                Cmd.Result test = Cmd.Run(exe, "-t -d \"" + TunDir + "\" -f \"" + TunConfigPath + "\"", 30000, Cmd.Utf8);
                if (!test.Ok)
                {
                    Log("TUN 引擎不接受生成的配置：" + LastLines(test.Output, 2));
                    nextTunRetry = DateTime.MaxValue;
                    return false;
                }

                Process p = TunLauncher(exe, "-d \"" + TunDir + "\" -f \"" + TunConfigPath + "\"", delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) Log("[tun] " + e.Data);
                }, Cmd.Utf8);
                lock (tunLock)
                {
                    tunProc = p;
                    if (job == IntPtr.Zero) job = JobObject.Create();
                    if (!JobObject.Assign(job, p)) Log("警告：无法把 TUN 引擎纳入作业对象，程序被强制结束时它可能残留。");
                }
                if (!WaitTunAdapter(TunAdapterWaitMs))
                {
                    StopTun();
                    Log("TUN 网卡没能在 " + TunAdapterWaitMs / 1000 + " 秒内出现，TUN 进程模式启动失败。" + TailOfLog() + AdapterNames());
                    RetryTunLater();
                    return false;
                }
                if (stopRequested || !tunnelOn)
                {
                    // 启动途中用户点了停止（或隧道断了）：这次启动作废，不留一个没人管的引擎
                    StopTun();
                    return false;
                }
                tunOn = true;
                tunRestarts = 0;
                nextTunRetry = DateTime.MinValue;
                lastUp = lastDown = -1;
                lastSample = DateTime.MinValue;
                Log("TUN 进程模式已启动（网卡 " + TunConfig.Device + "，引擎 PID " + p.Id + "）。列表里的 " + AppCfg.TunProcs.Count
                    + " 个程序访问任意 TCP 目标都经隧道由 B 机出站；它们查询的域名也由 B 机那一侧解析。");
                return true;
            }
            catch (Exception ex)
            {
                Log("TUN 启动异常: " + ex.Message);
                StopTun();
                RetryTunLater();
                return false;
            }
        }

        // 这次没起来：看门狗过一会儿再试（10 秒起，连续失败每次加 10 秒，最长 60 秒一次）
        private void RetryTunLater()
        {
            int seconds = Math.Min(60, 10 * Math.Max(1, tunRestarts));
            nextTunRetry = DateTime.Now.AddSeconds(seconds);
            Log("TUN 引擎将在 " + seconds + " 秒后自动重试。域名规则和 SOCKS 代理不受影响。");
        }

        // 当前网卡的名字。排查"虚拟网卡没出现"时用：偶尔它会带个后缀（QueqiaoTun 2）出现
        private static string AdapterNames()
        {
            StringBuilder sb = new StringBuilder();
            try { foreach (NicItem n in Nics.All()) { if (sb.Length > 0) sb.Append("、"); sb.Append(n.Alias); } }
            catch { }
            return sb.Length == 0 ? "" : " 当前网卡：" + sb;
        }

        private static bool WaitTunAdapter(int totalMs)
        {
            DateTime end = DateTime.Now.AddMilliseconds(totalMs);
            while (true)
            {
                if (Nics.Find(TunConfig.Device) != null) return true;
                if (DateTime.Now >= end) return false;
                Thread.Sleep(500);
            }
        }

        private string TailOfLog()
        {
            try { return " 最近一条引擎输出：" + LastLines(log == null ? "" : File.ReadAllText(Path.Combine(AppInfo.Dir, "queqiao-a.log")), 1); }
            catch { return ""; }
        }

        private static string LastLines(string text, int n)
        {
            if (text == null) return "";
            string[] lines = text.Replace("\r", "").Split('\n');
            StringBuilder sb = new StringBuilder();
            for (int i = Math.Max(0, lines.Length - n); i < lines.Length; i++)
            {
                string l = lines[i].Trim();
                if (l.Length == 0) continue;
                if (sb.Length > 0) sb.Append(" / ");
                sb.Append(l);
            }
            return sb.ToString();
        }

        // 结束自己启动的 TUN 引擎并清理残留。返回 true 表示它之前在运行
        private bool StopTun()
        {
            Process p;
            lock (tunLock) { p = tunProc; tunProc = null; }
            bool had = p != null || tunOn;
            tunOn = false;
            if (p != null)
            {
                try { if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); } }
                catch { }
                try { p.Close(); } catch { }
            }
            tunStoppedAt = DateTime.Now;
            // 引擎被强行结束时，它加在 QueqiaoTun 网卡上的路由和 DNS 设置可能留下来让机器断网：清掉
            if (had || Nics.Find(TunConfig.Device) != null) CleanupTunRoutes();
            if (!had) return false;
            Log("TUN 进程模式已停止。");
            Ui(delegate { if (lblRate != null) lblRate.Text = "隧道未运行"; if (spark != null) spark.Clear(); });
            return true;
        }

        // 删掉 QueqiaoTun 网卡上的全部路由、把它的 DNS 复位，再刷新本机的 DNS 缓存。
        // 脚本用 Base64 传给 PowerShell：命令行里的引号和中文容易被拆坏
        private void CleanupTunRoutes()
        {
            string script = "$ErrorActionPreference='SilentlyContinue'; "
                + "Get-NetAdapter -IncludeHidden | Where-Object { $_.Name -like 'QueqiaoTun*' } | ForEach-Object { Get-NetRoute -InterfaceIndex $_.ifIndex | Remove-NetRoute -Confirm:$false; Set-DnsClientServerAddress -InterfaceIndex $_.ifIndex -ResetServerAddresses }; "
                + "ipconfig /flushdns | Out-Null";
            Sh("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)), 30000);
        }

        // TUN 引擎自己退出了（崩溃、被安全软件结束），或者上一次没起来：隧道还在，就（再）把它拉起来。调用方在界面线程
        private void WatchTun()
        {
            if (!tunnelOn || !AppCfg.Tun || DateTime.Now < nextTunRetry) return;
            bool dead;
            lock (tunLock) { dead = tunProc == null || tunProc.HasExited; }
            // 引擎在运行，或者 StartTun 正在启动它（还没记为启动完成）：都不用管
            if (!dead) return;
            if (Interlocked.CompareExchange(ref tunBusy, 1, 0) != 0) return;
            Thread t = new Thread(delegate()
            {
                try
                {
                    bool crashed = tunOn;
                    lock (tunLock)
                    {
                        Process old = tunProc;
                        tunProc = null;
                        if (old != null) { try { old.Close(); } catch { } }
                    }
                    tunOn = false;
                    if (Nics.Find(TunConfig.Device) != null) CleanupTunRoutes();
                    if (stopRequested || !tunnelOn) return;
                    tunRestarts++;
                    Log(crashed
                        ? "TUN 引擎已退出，正在重新启动（第 " + tunRestarts + " 次）…"
                        : "正在重试启动 TUN 引擎（第 " + tunRestarts + " 次）…");
                    StartTun();
                }
                catch (Exception ex) { Log("TUN 守护异常: " + ex.Message); }
                finally { Interlocked.Exchange(ref tunBusy, 0); }
            });
            t.IsBackground = true;
            t.Start();
        }

        // 界面上 TUN 卡片的状态文字
        private void UpdateTunInfo()
        {
            int n = AppCfg.TunProcs.Count;
            lblTunInfo.Text = "已配置 " + n + " 个程序（改动后要重新启动隧道才生效）   ·   组件：" + TunFiles.Status(AppInfo.Dir);
        }

        // ---------- 活动连接与流量 ----------

        private void StatsTick()
        {
            bool tun;
            lock (tunLock) { tun = tunProc != null && !tunProc.HasExited; }
            if (tun) { PollTunStats(); return; }
            if (!tunnelOn)
            {
                if (lblConn.Text != "活动连接  —") { lblConn.Text = "活动连接  —"; lblRate.Text = "隧道未运行"; spark.Push(0); }
                return;
            }
            // 没开 TUN：数一数各本地监听上的连接
            int n = 0;
            try
            {
                List<Rule> rules = activeRules;
                if (rules == null) return;
                foreach (TcpConnectionInformation c in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
                {
                    if (c.State != TcpState.Established) continue;
                    string ip = c.LocalEndPoint.Address.ToString();
                    if (!ip.StartsWith("127.")) continue;
                    if (activeSocksPort > 0 && c.LocalEndPoint.Port == activeSocksPort) { n++; continue; }
                    foreach (Rule r in rules)
                        if (r.LocalIp == ip && r.LocalPort == c.LocalEndPoint.Port) { n++; break; }
                }
            }
            catch { }
            string text = "活动连接  " + n;
            if (lblConn.Text != text) lblConn.Text = text;
            lblRate.Text = activeSocksPort > 0 ? "经域名规则和 SOCKS 代理进入隧道的连接数" : "经域名规则进入隧道的连接数";
            spark.Push(n);
        }

        // 开了 TUN：每秒问一次引擎的控制接口，取连接数和上下行速率
        private void PollTunStats()
        {
            if (Interlocked.CompareExchange(ref statsBusy, 1, 0) != 0) return;
            int port = tunCtlPort;
            string secret = tunSecret;
            ThreadPool.QueueUserWorkItem(delegate
            {
                long up = -1, down = -1, conns = -1;
                try
                {
                    string body = HttpGet("http://127.0.0.1:" + port + "/connections", secret, 1500);
                    if (body != null)
                    {
                        up = Num(body, "uploadTotal");
                        down = Num(body, "downloadTotal");
                        conns = Regex.Matches(body, "\"metadata\"\\s*:").Count;
                    }
                }
                catch { }
                long u = up, d = down, c = conns;
                Ui(delegate
                {
                    Interlocked.Exchange(ref statsBusy, 0);
                    if (u < 0 || d < 0) { lblRate.Text = "TUN 引擎运行中，暂无流量数据"; return; }
                    DateTime now = DateTime.Now;
                    double dt = lastSample == DateTime.MinValue ? 1.0 : (now - lastSample).TotalSeconds;
                    if (dt < 0.2) dt = 1.0;
                    double upRate = lastUp < 0 ? 0 : Math.Max(0, (u - lastUp) / dt);
                    double downRate = lastDown < 0 ? 0 : Math.Max(0, (d - lastDown) / dt);
                    lastUp = u;
                    lastDown = d;
                    lastSample = now;
                    lblConn.Text = "活动连接  " + (c < 0 ? "—" : c.ToString());
                    lblRate.Text = "上行 " + FmtRate(upRate) + "   下行 " + FmtRate(downRate) + "（经 TUN）";
                    spark.Push((float)(upRate + downRate));
                });
            });
        }

        private static string HttpGet(string url, string bearer, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Proxy = null;           // 本机回环的请求不走系统代理
            if ((bearer ?? "").Length > 0) req.Headers.Add("Authorization", "Bearer " + bearer);
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        private static long Num(string body, string key)
        {
            Match m = Regex.Match(body, "\"" + key + "\"\\s*:\\s*(\\d+)");
            long v;
            return m.Success && long.TryParse(m.Groups[1].Value, out v) ? v : -1;
        }

        private static string FmtRate(double bps)
        {
            if (bps < 1024) return bps.ToString("0") + " B/s";
            if (bps < 1024 * 1024) return (bps / 1024.0).ToString("0.0") + " KB/s";
            return (bps / 1024.0 / 1024.0).ToString("0.00") + " MB/s";
        }

        // ---------- 自检里的附加项 ----------

        private List<string> ExtrasCheck()
        {
            List<string> lines = new List<string>();
            NicItem lan = Nics.Find(AppCfg.LanAlias);
            lines.Add("内网网卡: " + (lan == null ? "未识别（外网隔离不会启用）" : lan.Alias + " " + string.Join(",", lan.IPv4.ToArray())
                + (lan.Gateways.Count > 0 ? " 网关 " + string.Join(",", lan.Gateways.ToArray()) : "")));
            string iso;
            if (!AppCfg.Isolate) iso = "未启用";
            else
            {
                IsolatePlan p = PlanIsolation();
                iso = !tunnelOn ? "已启用（隧道运行时生效）" : !isolationOn ? "已启用，但没有生效：" + (p.Error ?? "未知原因") : "已生效（阻断 " + p.BlockedV4.Count + " 个公网地址段）";
            }
            lines.Add("外网隔离: " + iso);
            string tun;
            if (!AppCfg.Tun) tun = "未启用";
            else
            {
                bool alive;
                lock (tunLock) { alive = tunProc != null && !tunProc.HasExited; }
                tun = !tunnelOn ? "已启用（隧道运行时启动；组件：" + TunFiles.Status(AppInfo.Dir) + "）" : alive ? "运行中" : "已启用，但没有运行。组件：" + TunFiles.Status(AppInfo.Dir);
            }
            lines.Add("TUN 进程模式: " + tun);
            return lines;
        }

        // ---------- 进程分析 / 管理 TUN 进程 ----------

        private static List<Rule> CloneRules(List<Rule> rules)
        {
            List<Rule> l = new List<Rule>();
            foreach (Rule r in rules) l.Add(new Rule(r.Host, r.LocalIp, r.LocalPort, r.RemotePort));
            return l;
        }

        private void OnAnalyze()
        {
            List<Rule> existing;
            try { existing = GridToRules(); }
            catch (Exception) { existing = CloneRules(AppCfg.Rules); }      // 表格里有没填完的行：按已保存的规则判断重复
            int before = existing.Count;
            List<string> tunBefore = new List<string>(AppCfg.TunProcs);
            using (ProcForm f = new ProcForm(existing, new List<string>(AppCfg.TunProcs)))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                foreach (Rule r in f.NewRules)
                {
                    if (AppCfg.Rules.Count >= 60) { Log("规则数量已达上限（60 条），多出的规则没有加入。"); break; }
                    AppCfg.Rules.Add(r);
                }
                AppCfg.TunProcs = new List<string>(f.TunProcs);
            }
            RefreshGrid();
            ReportSave(AppCfg.Save());
            UpdateTunInfo();
            int added = AppCfg.Rules.Count - before;
            bool tunChanged = tunBefore.Count != AppCfg.TunProcs.Count;
            string msg = "";
            if (added > 0) msg += "已加入 " + added + " 条规则。";
            if (tunChanged) msg += (msg.Length > 0 ? "\r\n" : "") + "TUN 进程列表已更新（现在 " + AppCfg.TunProcs.Count + " 个程序）。";
            if (msg.Length == 0) return;
            Log("进程分析：" + msg.Replace("\r\n", " "));
            Msg.Info(msg + "\r\n\r\n请点「停止」再「启动鹊桥」让改动生效，然后重新打开那些程序。", Caption);
        }
    }
}
