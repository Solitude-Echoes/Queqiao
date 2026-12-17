using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Queqiao;
using QueqiaoA;
using QueqiaoB;

namespace Queqiao.Tools
{
    // 生成使用手册用的界面截图：2 倍分辨率，界面上的数据全是虚构的示例。
    // 只画界面，不碰系统：网卡列表换成固定的示例，外部命令换成空操作，B 端的路径指到临时目录。
    // 输出目录由 make_screenshots.cmd 传入（默认 docs\images）；直接运行这个 exe 而不带参数时，输出到 exe 旁边的 docs\images。
    //   tools\make_screenshots.cmd <输出目录>
    internal static class Screenshots
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        [STAThread]
        private static int Main(string[] args)
        {
            string outDir = args.Length > 0 ? args[0] : Path.Combine(AppInfo.Dir, "docs", "images");
            Directory.CreateDirectory(outDir);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Msg.Handler = delegate(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon) { return DialogResult.OK; };
            // 外部命令一律不执行。netsh 的删除 / 更新按真实行为应答（退出码 1 + "没有匹配的规则"），日志才不会出现"已移除规则"这种没发生的事
            Func<string, string, int, Cmd.Result> noop = delegate(string exe, string a, int t)
            {
                if (exe == "netsh" && (a.Contains("delete rule") || a.Contains("set rule")))
                    return new Cmd.Result { ExitCode = 1, Output = "没有与指定标准相匹配的规则。" };
                return new Cmd.Result { ExitCode = 0, Output = "" };
            };
            QueqiaoA.MainForm.Shell = noop;
            QueqiaoB.MainForm.Shell = noop;
            Nics.Provider = delegate { return SampleNics(); };
            Theme.Simulate = true;      // 不按这台机器的真实 DPI，统一按下面指定的比例出图
            Theme.SetFactor(2F);        // 2 倍分辨率
            QueqiaoB.MainForm.AccountHint = "DESKTOP-B7\\Administrator";

            string tmp = Path.Combine(Path.GetTempPath(), "queqiao_screenshots_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);

            // 1) 角色选择
            using (RoleForm role = new RoleForm()) Shot(role, Path.Combine(outDir, "ui-role.png"));

            // 2) A 端三个页面
            AppCfg.Server = "10.10.10.1";
            AppCfg.Port = 22;
            AppCfg.User = "DESKTOP-B7\\Administrator";
            AppCfg.KeyPath = @"C:\Users\operator\.ssh\queqiao_link";
            AppCfg.NicAlias = "USB 千兆网卡";
            AppCfg.LanAlias = "以太网";
            AppCfg.LaunchPath = "";
            AppCfg.LaunchName = "";
            AppCfg.AutoNic = true;
            AppCfg.Isolate = false;
            AppCfg.Socks = false;
            AppCfg.Tun = false;
            AppCfg.TunProcs = new List<string>();
            AppCfg.AddDefaults();
            using (QueqiaoA.MainForm a = new QueqiaoA.MainForm())
            {
                HideTray(a);
                ((TextBox)Get(a, "txtKey")).Text = @"C:\Users\operator\.ssh\queqiao_link";
                // 截图工具自己的目录里没有 TUN 组件；手册里的截图要展示完整发行包的样子
                Action showComponentsReady = delegate
                {
                    ((Label)Get(a, "lblTunInfo")).Text = "已配置 " + AppCfg.TunProcs.Count + " 个程序（改动后要重新启动隧道才生效）   ·   组件：组件就绪（mihomo " + TunFiles.MihomoVersion + "）";
                };
                showComponentsReady();
                a.ShowPage(0);
                Shot(a, Path.Combine(outDir, "ui-a-link.png"));

                a.ShowPage(1);
                Shot(a, Path.Combine(outDir, "ui-a-rules.png"));

                // 运行监控：画出"隧道运行中"的样子
                Call(a, "UpdateStatus", "运行中 · 3 条规则 · 隧道 PID 4312", Color.Green);
                Call(a, "SetRunningButtons", false);       // 运行中：「启动」不可点，「停止」可点
                ((Label)Get(a, "lblConn")).Text = "活动连接  4";
                ((Label)Get(a, "lblRate")).Text = "经域名规则进入隧道的连接数";
                Sparkline spark = (Sparkline)Get(a, "spark");
                foreach (float v in new float[] { 0, 1, 2, 2, 3, 3, 4, 3, 4, 4, 3, 4 }) spark.Push(v);
                Log(a, "隧道已建立，本地监听正常。正在写入 hosts…");
                Log(a, "hosts 已更新。");
                Log(a, "运行中 · 3 条规则 · 隧道 PID 4312");
                a.ShowPage(2);
                Shot(a, Path.Combine(outDir, "ui-a-monitor.png"));

                // 连接配置页的另一个样子：勾选了 TUN 进程模式（列表里有两个程序）和外网隔离
                AppCfg.Tun = true;
                AppCfg.TunProcs = new List<string> { @"C:\Program Files\ZCode\ZCode.exe", @"D:\Tools\AI Studio\studio.exe" };
                AppCfg.Isolate = true;
                Call(a, "LoadCfgToUi");
                showComponentsReady();
                a.ShowPage(0);
                Shot(a, Path.Combine(outDir, "ui-a-tun.png"));
                AppCfg.Tun = false;
                AppCfg.TunProcs = new List<string>();
                AppCfg.Isolate = false;
            }

            // 2b) 进程分析窗口：进程列表、TCP 连接和域名全部是虚构的示例
            ProcInfo.ProcessLister = delegate { return SampleProcesses(); };
            ProcInfo.TcpLister = delegate { return SampleConnections(); };
            ProcInfo.DnsCacheLister = delegate { return SampleDns(); };
            using (ProcForm pf = new ProcForm(CloneRules(AppCfg.Rules), new List<string> { @"C:\Program Files\ZCode\ZCode.exe" }))
            {
                DpiForm.NoActivateWhenShown = true;
                pf.ShowInTaskbar = false;
                pf.Opacity = 0;
                pf.StartPosition = FormStartPosition.Manual;
                pf.Location = new Point(-20000, -20000);
                pf.Show();
                ListView procs = (ListView)Get(pf, "lvProc");
                PumpUntil(delegate { return procs.Items.Count > 0; }, 5000);
                for (int i = 0; i < procs.Items.Count; i++)
                    if (((ProcEntry)procs.Items[i].Tag).Name == "studio") { procs.Items[i].Selected = true; procs.Items[i].Focused = true; }
                ListView conns = (ListView)Get(pf, "lvConn");
                PumpUntil(delegate { return conns.Items.Count >= 3; }, 5000);
                Shot(pf, Path.Combine(outDir, "ui-proc.png"));
            }
            ProcInfo.ProcessLister = ProcInfo.Processes;
            ProcInfo.TcpLister = ProcInfo.TcpOwners;
            ProcInfo.DnsCacheLister = ProcInfo.DnsCache;

            // 3) B 端三个页面（路径全部指到临时目录，不读真实的 ProgramData）
            string pd = Path.Combine(tmp, "ProgramData");
            Directory.CreateDirectory(pd);
            QueqiaoB.MainForm.ProgramDataDir = pd;
            QueqiaoB.MainForm.SshdConfigDir = Path.Combine(pd, "ssh");
            QueqiaoB.MainForm.SshdConfigPath = Path.Combine(QueqiaoB.MainForm.SshdConfigDir, "sshd_config");
            QueqiaoB.MainForm.SshdConfigBackup = Path.Combine(QueqiaoB.MainForm.SshdConfigDir, "sshd_config.before-queqiao");
            QueqiaoB.MainForm.AdminKeysPath = Path.Combine(QueqiaoB.MainForm.SshdConfigDir, "administrators_authorized_keys");
            QueqiaoB.MainForm.InstallDir = Path.Combine(tmp, "OpenSSH");
            BCfg.NicAlias = "USB 千兆网卡";
            BCfg.LocalIp = "10.10.10.1";
            BCfg.Prefix = 24;
            BCfg.Port = 22;
            using (QueqiaoB.MainForm b = new QueqiaoB.MainForm())
            {
                HideTray(b);
                Call(b, "SetHead", "SSH 服务运行中", Theme.Success, false);
                b.ShowPage(0);
                ((Label)Get(b, "lblSvc")).Text = "服务：sshd = 运行中";
                ((Label)Get(b, "lblListen")).Text = "监听：10.10.10.1:22 = 正常";
                ((Label)Get(b, "lblListen")).ForeColor = Theme.Success;
                ((Label)Get(b, "lblPath")).Text = "程序：C:\\Program Files\\OpenSSH\\sshd.exe";
                Shot(b, Path.Combine(outDir, "ui-b-link.png"));

                b.ShowPage(1);
                ((TextBox)Get(b, "txtKeys")).Text = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExampleExampleExampleExampleExampleExam user@a-machine";
                Shot(b, Path.Combine(outDir, "ui-b-keys.png"));

                // 状态页：先让 RefreshStatus 按真实状态刷新一遍（证明它不会抛异常），再摆出示例数据
                Call(b, "RefreshStatus");
                Call(b, "SetHead", "SSH 服务运行中", Theme.Success, false);
                b.ShowPage(2);
                ((Label)Get(b, "lblSvcState")).Text = "SSH 服务：运行中";
                ((Label)Get(b, "lblSessions")).Text = "SSH 会话  1";
                ((Label)Get(b, "lblConnHint")).Text = "监听 10.10.10.1:22 正常";
                ((Label)Get(b, "lblConnHint")).ForeColor = Theme.Success;
                ((ActivityRing)Get(b, "ring")).Mode = ActivityRing.RingState.Running;
                Sparkline sparkB = (Sparkline)Get(b, "spark");
                foreach (float v in new float[] { 0, 0, 1, 1, 1, 0, 1, 1, 1, 1 }) sparkB.Push(v);
                Log(b, "SSH 服务已启动（开机自启，异常退出 5 秒后自动重启）。");
                Log(b, "防火墙规则已就绪：TCP 22 仅允许 10.10.10.0/24");
                Shot(b, Path.Combine(outDir, "ui-b-status.png"));
            }

            try { Directory.Delete(tmp, true); } catch { }
            Console.WriteLine("screenshots written to " + outDir);
            return 0;
        }

        private static object Get(object o, string name) { return o.GetType().GetField(name, Any).GetValue(o); }

        private static object Call(object o, string method, params object[] args)
        {
            return o.GetType().GetMethod(method, Any).Invoke(o, args);
        }

        private static void Log(object form, string text) { Call(form, "Log", text); }

        private static void HideTray(Form f)
        {
            NotifyIcon tray = (NotifyIcon)Get(f, "tray");
            if (tray != null) tray.Visible = false;
        }

        private static void PumpUntil(Func<bool> cond, int ms)
        {
            DateTime end = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < end)
            {
                Application.DoEvents();
                if (cond()) return;
                System.Threading.Thread.Sleep(15);
            }
            Application.DoEvents();
        }

        private static List<Rule> CloneRules(List<Rule> rules)
        {
            List<Rule> l = new List<Rule>();
            foreach (Rule r in rules) l.Add(new Rule(r.Host, r.LocalIp, r.LocalPort, r.RemotePort));
            return l;
        }

        private static ProcEntry Proc(string name, int pid, string path)
        {
            ProcEntry e = new ProcEntry();
            e.Name = name; e.Pid = pid; e.Path = path;
            return e;
        }

        // 进程分析窗口里的示例进程
        private static List<ProcEntry> SampleProcesses()
        {
            List<ProcEntry> l = new List<ProcEntry>();
            l.Add(Proc("chrome", 6110, @"C:\Program Files\Google\Chrome\Application\chrome.exe"));
            l.Add(Proc("explorer", 2140, @"C:\Windows\explorer.exe"));
            l.Add(Proc("studio", 4188, @"D:\Tools\AI Studio\studio.exe"));
            l.Add(Proc("studio_helper", 4300, @"D:\Tools\AI Studio\studio_helper.exe"));
            l.Add(Proc("WeChat", 5577, @"D:\Apps\WeChat\WeChat.exe"));
            l.Add(Proc("ZCode", 5124, @"C:\Program Files\ZCode\ZCode.exe"));
            return l;
        }

        // studio（PID 4188）的示例连接：有域名的、没有域名的、内网的各一条
        private static List<TcpConn> SampleConnections()
        {
            List<TcpConn> l = new List<TcpConn>();
            l.Add(Conn(4188, "10.20.34.21", 51022, "1.2.3.4", 443, System.Net.NetworkInformation.TcpState.Established));
            l.Add(Conn(4188, "10.20.34.21", 51023, "5.6.7.8", 443, System.Net.NetworkInformation.TcpState.Established));
            l.Add(Conn(4188, "10.20.34.21", 51030, "9.9.9.9", 443, System.Net.NetworkInformation.TcpState.Established));
            l.Add(Conn(4188, "10.20.34.21", 51041, "10.20.34.8", 8080, System.Net.NetworkInformation.TcpState.CloseWait));
            l.Add(Conn(6110, "10.20.34.21", 52200, "8.8.4.4", 443, System.Net.NetworkInformation.TcpState.Established));
            l.Add(Conn(5124, "10.20.34.21", 52310, "5.6.7.8", 443, System.Net.NetworkInformation.TcpState.Established));
            return l;
        }

        private static TcpConn Conn(int pid, string local, int localPort, string remote, int remotePort, System.Net.NetworkInformation.TcpState state)
        {
            TcpConn c = new TcpConn();
            c.Pid = pid; c.LocalIp = local; c.LocalPort = localPort; c.RemoteIp = remote; c.RemotePort = remotePort; c.State = state;
            return c;
        }

        private static Dictionary<string, string> SampleDns()
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            d["1.2.3.4"] = "api.example-ai.com";
            d["5.6.7.8"] = "cdn.example-ai.com";
            d["8.8.4.4"] = "www.example.com";
            return d;
        }

        // 隐身显示一次（控件有了句柄才会参与绘制），再把整个窗口画成图片
        private static void Shot(Form f, string path)
        {
            f.ShowInTaskbar = false;
            f.Opacity = 0;
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-20000, -20000);
            f.Show();
            Application.DoEvents();
            Application.DoEvents();
            using (Bitmap bmp = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(path, ImageFormat.Png);
            }
            Console.WriteLine("  " + Path.GetFileName(path) + " " + f.Width + "x" + f.Height);
        }

        // 虚构的示例网卡：手册和 README 的截图都用这一套
        private static List<NicItem> SampleNics()
        {
            List<NicItem> l = new List<NicItem>();
            NicItem lan = new NicItem("以太网", "Intel(R) Ethernet Connection (7) I219-V");
            lan.Up = true; lan.Wired = true;
            lan.IPv4.Add("10.20.34.56"); lan.Prefix.Add(22);
            lan.Gateways.Add("10.20.32.1"); lan.Dns.Add("10.20.32.10");
            l.Add(lan);
            NicItem usb = new NicItem("USB 千兆网卡", "Realtek USB Gigabit Ethernet");
            usb.Up = true; usb.Wired = true;
            usb.IPv4.Add("10.10.10.2"); usb.Prefix.Add(24);
            l.Add(usb);
            NicItem wifi = new NicItem("WLAN", "Intel(R) Wi-Fi 6 AX201 160MHz");
            wifi.Up = false; wifi.Wired = false;
            l.Add(wifi);
            NicItem vm = new NicItem("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter for VMnet8");
            vm.Up = true; vm.Wired = true;
            vm.IPv4.Add("192.168.137.1"); vm.Prefix.Add(24);
            l.Add(vm);
            return l;
        }
    }
}
