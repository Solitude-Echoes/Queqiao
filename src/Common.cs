using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Queqiao
{
    // 两个角色共用的小工具：提示框、外部命令、日志、主题与缩放、网卡信息、界面基类

    // 一块网卡的只读快照。界面只认这个类型，不直接碰系统接口——测试和截图工具可以换成固定的示例数据，
    // 这样公开文档里不会出现测试机器的真实网卡名和地址
    internal class NicItem
    {
        public string Alias, Description;
        public bool Up;
        public bool Wired;                      // 以太网（否则按无线或其它类型处理）
        public List<string> IPv4 = new List<string>();
        public List<int> Prefix = new List<int>();
        public List<string> IPv6Global = new List<string>();   // 非链路本地的 IPv6
        public List<string> Gateways = new List<string>();
        public List<string> Dns = new List<string>();

        public NicItem(string a, string d) { Alias = a; Description = d; }

        public override string ToString() { return Alias + "  |  " + Description; }

        // 描述里带这些词的多半是虚拟网卡（VMware、Hyper-V、TAP、VPN 客户端），不能当作内网网卡
        public bool LooksVirtual
        {
            get
            {
                string s = (Description ?? "").ToLowerInvariant();
                string[] marks = { "vmware", "virtualbox", "vbox", "hyper-v", "bluetooth", "wi-fi direct", "npcap", "loopback", "tap-", "tun,", "wintun", "vpn", "virtual", "virtualadapter", "wan miniport", "kernel debug", "虚拟" };
                foreach (string m in marks) if (s.Contains(m)) return true;
                return (Alias ?? "").StartsWith("QueqiaoTun", StringComparison.OrdinalIgnoreCase);
            }
        }

        public bool LooksUsb
        {
            get { return (Description ?? "").ToLowerInvariant().Contains("usb"); }
        }
    }

    internal static class Nics
    {
        // 系统的真实网卡列表；测试和截图工具把 Provider 换成固定的示例数据
        internal static readonly Func<List<NicItem>> Default = DefaultList;
        internal static Func<List<NicItem>> Provider = Default;

        internal static List<NicItem> All()
        {
            try
            {
                List<NicItem> l = Provider();
                return l ?? new List<NicItem>();
            }
            catch { return new List<NicItem>(); }
        }

        internal static NicItem Find(string alias)
        {
            if ((alias ?? "").Length == 0) return null;
            foreach (NicItem n in All()) if (n.Alias == alias) return n;
            return null;
        }

        private static List<NicItem> DefaultList()
        {
            List<NicItem> list = new List<NicItem>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                NicItem it = new NicItem(ni.Name, ni.Description);
                it.Up = ni.OperationalStatus == OperationalStatus.Up;
                it.Wired = ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet
                    || ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet
                    || ni.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT;
                try
                {
                    IPInterfaceProperties p = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation u in p.UnicastAddresses)
                    {
                        if (u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        {
                            if (u.Address.ToString().StartsWith("169.254.")) continue;
                            it.IPv4.Add(u.Address.ToString());
                            it.Prefix.Add(u.PrefixLength);
                        }
                        else if (u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                        {
                            string v6 = u.Address.ToString();
                            if (v6.StartsWith("fe80") || v6 == "::1") continue;
                            it.IPv6Global.Add(v6);
                        }
                    }
                    foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                        if (g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0") it.Gateways.Add(g.Address.ToString());
                    foreach (IPAddress d in p.DnsAddresses)
                        if (d.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) it.Dns.Add(d.ToString());
                }
                catch { }
                list.Add(it);
            }
            return list;
        }
    }

    internal static class Msg
    {
        // 所有弹窗都从这里走；自动化测试时替换掉，避免阻塞
        internal static Func<string, string, MessageBoxButtons, MessageBoxIcon, DialogResult> Handler =
            delegate(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
            {
                return MessageBox.Show(text, caption, buttons, icon);
            };

        internal static void Info(string text, string caption)
        {
            Handler(text, caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        internal static void Warn(string text, string caption)
        {
            Handler(text, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        internal static bool Confirm(string text, string caption)
        {
            return Handler(text, caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }
    }

    internal static class Cmd
    {
        internal sealed class Result
        {
            public string Output = "";
            public int ExitCode = -1;
            public bool TimedOut;
            public bool Ok { get { return !TimedOut && ExitCode == 0; } }
        }

        // 中文系统上 netsh/sc/PowerShell 的输出是 OEM 代码页（如 GBK），ssh 是 UTF-8
        internal static readonly Encoding SystemEncoding = PickSystemEncoding();
        internal static readonly Encoding Utf8 = new UTF8Encoding(false);

        private static Encoding PickSystemEncoding()
        {
            try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
            catch { return Encoding.Default; }
        }

        internal static Result Run(string exe, string args, int timeoutMs)
        {
            return Run(exe, args, timeoutMs, SystemEncoding);
        }

        // 异步读取 stdout/stderr，避免两个管道互相等待造成死锁
        internal static Result Run(string exe, string args, int timeoutMs, Encoding enc)
        {
            Result r = new Result();
            StringBuilder sb = new StringBuilder();
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = enc;
                psi.StandardErrorEncoding = enc;
                using (Process p = new Process())
                {
                    p.StartInfo = psi;
                    DataReceivedEventHandler onLine = delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        lock (sb) sb.AppendLine(e.Data);
                    };
                    p.OutputDataReceived += onLine;
                    p.ErrorDataReceived += onLine;
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        r.TimedOut = true;
                        try { p.Kill(); } catch { }
                        p.WaitForExit(3000);
                    }
                    else
                    {
                        p.WaitForExit(5000);   // 等异步读取把剩余输出收完
                        r.ExitCode = p.ExitCode;
                    }
                }
            }
            catch (Exception ex) { r.Output = "[错误] " + ex.Message; r.ExitCode = -1; }
            lock (sb)
            {
                string body = sb.ToString().Trim();
                if (body.Length > 0) r.Output = r.Output.Length > 0 ? r.Output + "\r\n" + body : body;
            }
            if (r.TimedOut) r.Output += (r.Output.Length > 0 ? "\r\n" : "") + "[超时]";
            return r;
        }

        // 需要一直跑着的子进程（ssh、mihomo）：只接 stderr/stdout 的逐行输出，超时由调用方决定
        internal static Process Start(string exe, string args, DataReceivedEventHandler onLine, Encoding enc)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = true;
            psi.StandardOutputEncoding = enc;
            psi.StandardErrorEncoding = enc;
            Process p = new Process();
            p.StartInfo = psi;
            p.OutputDataReceived += onLine;
            p.ErrorDataReceived += onLine;
            p.Start();
            p.StandardInput.Close();     // 不给子进程任何标准输入，免得它在后台等输入
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            return p;
        }
    }

    internal class AppLog
    {
        private TextBox box;
        private string path;
        private readonly object sync = new object();
        private int ownerThread = Thread.CurrentThread.ManagedThreadId;   // 构造它的界面线程
        private const int MaxLines = 1000;

        // 界面文本框（限量，避免长时间运行越来越卡）+ 程序目录下的日志文件（超过 2MB 时轮换为 .old）
        internal AppLog(TextBox box, string path)
        {
            this.box = box;
            this.path = path;
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
                {
                    if (File.Exists(path + ".old")) File.Delete(path + ".old");
                    File.Move(path, path + ".old");
                }
            }
            catch { }
        }

        internal void Write(string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg + "\r\n";
            lock (sync) { try { File.AppendAllText(path, line, Cmd.Utf8); } catch { } }
            TextBox t = box;
            if (t == null || t.IsDisposed || t.Disposing) return;   // 退出过程中后台线程仍可能写日志
            if (Thread.CurrentThread.ManagedThreadId == ownerThread) { Append(t, line); return; }
            // 窗体还没显示出来时控件没有句柄，后台线程这时不能去碰它（会把句柄建在错误的线程上）
            if (!t.IsHandleCreated) return;
            try { t.BeginInvoke(new MethodInvoker(delegate { Append(t, line); })); }
            catch (InvalidOperationException) { }
        }

        private static void Append(TextBox t, string line)
        {
            if (t.IsDisposed || t.Disposing) return;
            if (t.Lines.Length > MaxLines)
            {
                // 只保留后半部分
                string[] all = t.Lines;
                string[] keep = new string[all.Length / 2];
                for (int i = 0; i < keep.Length; i++) keep[i] = all[all.Length - keep.Length + i];
                t.Lines = keep;
            }
            t.AppendText(line);
        }
    }

    internal static class Net
    {
        internal static string PrefixToMask(int p)
        {
            if (p <= 0) return "0.0.0.0";
            if (p >= 32) return "255.255.255.255";
            return Format(0xFFFFFFFFu << (32 - p));
        }

        // 所在子网，如 10.10.10.1/24 -> 10.10.10.0/24
        internal static string Subnet(string ip, int prefix)
        {
            IPAddress addr;
            if (!IPAddress.TryParse(ip, out addr)) return ip + "/" + prefix;
            byte[] b = addr.GetAddressBytes();
            if (b.Length != 4) return ip + "/" + prefix;
            if (prefix < 0) prefix = 0;
            if (prefix > 32) prefix = 32;
            uint v = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
            return Format(v & (prefix == 0 ? 0u : (0xFFFFFFFFu << (32 - prefix)))) + "/" + prefix;
        }

        private static string Format(uint v)
        {
            return string.Format("{0}.{1}.{2}.{3}", (v >> 24) & 255, (v >> 16) & 255, (v >> 8) & 255, v & 255);
        }

        internal static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        // 127.0.0.0/8 整段都是回环（IPAddress.IsLoopback 只认 127.0.0.1，不能用）
        internal static bool IsIpv4Loopback(IPAddress a)
        {
            if (a == null || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            return a.GetAddressBytes()[0] == 127;
        }

        // IPv4 字符串 <-> 32 位整数（主机序）
        internal static bool TryToUint(string ip, out uint v)
        {
            v = 0;
            IPAddress a;
            if (!IPAddress.TryParse(ip ?? "", out a) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            byte[] b = a.GetAddressBytes();
            v = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
            return true;
        }

        internal static string FromUint(uint v) { return Format(v); }

        internal static uint MaskOf(int prefix)
        {
            if (prefix <= 0) return 0;
            if (prefix >= 32) return 0xFFFFFFFFu;
            return 0xFFFFFFFFu << (32 - prefix);
        }

        // 解析 a.b.c.d/n；成功时 net 为网络地址（主机位已清零）
        internal static bool TryParseCidr(string text, out uint net, out int prefix)
        {
            net = 0; prefix = -1;
            string t = (text ?? "").Trim();
            int slash = t.IndexOf('/');
            IPAddress a;
            if (!IPAddress.TryParse(slash < 0 ? t : t.Substring(0, slash), out a) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            int p = 32;
            if (slash >= 0 && (!int.TryParse(t.Substring(slash + 1), out p) || p < 0 || p > 32)) return false;
            uint v;
            if (!TryToUint(a.ToString(), out v)) return false;
            net = v & MaskOf(p);
            prefix = p;
            return true;
        }

        internal static string Cidr(uint net, int prefix) { return FromUint(net) + "/" + prefix; }

        // 是否落在子网 ip/prefix 内
        internal static bool InSubnet(uint addr, uint net, int prefix) { return (addr & MaskOf(prefix)) == net; }

        internal static bool IsRoutableIpv4(string ip)
        {
            IPAddress a;
            return IPAddress.TryParse(ip ?? "", out a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && !IsIpv4Loopback(a) && !a.ToString().StartsWith("0.");
        }

        // 找一个现在空闲的本地回环端口，给需要固定端口的子进程用（TUN 引擎的控制接口）。
        // 不用"绑 0 号端口再放开"的做法：系统分的是动态端口段里的号，紧接着任何一条出站连接
        // （包括子进程自己的）都可能拿到同一个号，子进程再绑就失败了
        internal static int FreeLoopbackPort()
        {
            Random rng = new Random();
            for (int i = 0; i < 25; i++)
            {
                int port = rng.Next(20000, 45000);
                try
                {
                    System.Net.Sockets.TcpListener l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
                    try { l.Start(); }
                    finally { l.Stop(); }
                    return port;
                }
                catch { }          // 被占用，或在系统的保留端口段里：换一个
            }
            return 0;
        }
    }

    internal static class Files
    {
        internal static string Sha256(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (SHA256 h = SHA256.Create())
                    return BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
            catch { return null; }
        }
    }

    internal static class AppInfo
    {
        internal const string Caption = "鹊桥";

        // 对外显示的版本号，唯一来源是 AssemblyInfo.cs 的 AssemblyFileVersion（发行包文件名也取自它）
        internal static string Version
        {
            get
            {
                try { return FileVersionInfo.GetVersionInfo(Assembly.GetExecutingAssembly().Location).FileVersion ?? "1.0"; }
                catch { return "1.0"; }
            }
        }

        // 程序目录
        internal static string Dir { get { return Path.GetDirectoryName(Application.ExecutablePath); } }
    }

    internal static class Qq
    {
        // OpenSSH 要求密钥类文件只有属主/SYSTEM/管理员可访问，否则直接拒绝使用
        internal static Cmd.Result TightenKeyAcl(string path, bool includeCurrentUser)
        {
            string args = "\"" + path + "\" /inheritance:r /grant:r *S-1-5-18:F /grant:r *S-1-5-32-544:F";
            if (includeCurrentUser)
            {
                try { args += " /grant:r *" + WindowsIdentity.GetCurrent().User.Value + ":F"; }
                catch { }
            }
            return Cmd.Run("icacls.exe", args, 15000);
        }
    }

    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] internal static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] internal static extern int GetDeviceCaps(IntPtr hDC, int index);

        // 屏幕的系统 DPI（主显示器）。GDI 缩放下，屏幕 DC 报告的就是主显示器的 DPI
        internal static float SystemDpi()
        {
            IntPtr dc = GetDC(IntPtr.Zero);
            try
            {
                if (dc == IntPtr.Zero) return 96F;
                int dpi = GetDeviceCaps(dc, 88);     // LOGPIXELSX
                return dpi <= 0 ? 96F : (float)dpi;
            }
            finally { ReleaseDC(IntPtr.Zero, dc); }
        }
    }

    // 配色、字体与缩放比例。界面一律按 96 DPI 设计，所有尺寸经过 S() 换算成当前 DPI 下的像素
    internal static class Theme
    {
        internal static readonly Color Bg = Color.FromArgb(243, 245, 248);
        internal static readonly Color Sidebar = Color.FromArgb(24, 32, 46);
        internal static readonly Color SidebarSel = Color.FromArgb(44, 58, 82);
        internal static readonly Color SidebarText = Color.FromArgb(126, 148, 176);
        internal static readonly Color Text = Color.FromArgb(45, 55, 65);
        internal static readonly Color Sub = Color.FromArgb(112, 124, 140);
        internal static readonly Color Border = Color.FromArgb(222, 226, 233);
        internal static readonly Color Primary = Color.FromArgb(37, 99, 235);
        internal static readonly Color PrimaryDark = Color.FromArgb(29, 78, 216);
        internal static readonly Color Success = Color.FromArgb(22, 140, 90);
        internal static readonly Color Warning = Color.FromArgb(200, 128, 20);
        internal static readonly Color Danger = Color.FromArgb(198, 60, 60);
        internal static readonly Color InputBg = Color.FromArgb(250, 251, 253);

        // 当前缩放比例：窗口所在显示器的 DPI / 96。随窗口跨显示器移动而变化
        internal static float Factor = 1F;

        // 测试和截图工具用：为 true 时窗体不再按显示器的真实 DPI 修正缩放比例，完全听 SetFactor 的
        internal static bool Simulate = false;

        internal static int S(int v) { return (int)Math.Round(v * Factor); }

        private static Dictionary<int, Font> fonts = new Dictionary<int, Font>();
        private static Dictionary<int, Font> monos = new Dictionary<int, Font>();
        // 上一次缩放时的字体。控件要等调用方重新指定字体之后才不再使用它们，所以留到下一次缩放时再释放
        private static List<Font> retired = new List<Font>();

        private static int Key(float size, FontStyle style) { return (int)Math.Round(size * 10) * 64 + (int)style; }

        internal static Font Font(float size) { return Font(size, FontStyle.Regular); }

        internal static Font Font(float size, FontStyle style)
        {
            int k = Key(size, style);
            Font f;
            if (!fonts.TryGetValue(k, out f))
            {
                f = new Font("Microsoft YaHei", size * Factor, style, GraphicsUnit.Point);
                fonts[k] = f;
            }
            return f;
        }

        internal static Font Mono(float size)
        {
            int k = (int)Math.Round(size * 10);
            Font f;
            if (!monos.TryGetValue(k, out f))
            {
                f = new Font("Consolas", size * Factor, FontStyle.Regular, GraphicsUnit.Point);
                monos[k] = f;
            }
            return f;
        }

        // 缩放比例变了：按新比例重新生成字体。调用方随后必须给所有控件重新指定字体。
        // 上一代的字体不在这里释放：此刻可能还有控件正在用它们绘制，立刻释放会让绘制抛出"参数无效"
        internal static void SetFactor(float f)
        {
            if (f <= 0 || Math.Abs(f - Factor) < 0.01f) return;
            Factor = f;
            foreach (Font x in retired) { try { x.Dispose(); } catch { } }
            retired.Clear();
            foreach (Font x in fonts.Values) retired.Add(x);
            foreach (Font x in monos.Values) retired.Add(x);
            fonts.Clear();
            monos.Clear();
        }

        // 圆角矩形路径
        internal static GraphicsPath Round(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            if (d <= 1) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    internal static class AppIcon
    {
        private static Icon small, large;

        private static Icon Load(int size)
        {
            try
            {
                Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Queqiao.ico");
                if (s == null) return null;
                return new Icon(s, size, size);
            }
            catch { return null; }
        }

        // 托盘和窗口标题栏用的图标：来自编译进 exe 的 Queqiao.ico，没有时退回系统默认图标
        internal static Icon Small { get { return small ?? (small = Load(16) ?? SystemIcons.Application); } }
        internal static Icon Large { get { return large ?? (large = Load(32) ?? SystemIcons.Application); } }
    }

    // 所有窗口的基类：缩放完全由 Theme.Factor 负责（AutoScaleMode = None），窗口跨 DPI 不同的显示器时重新排版。
    // 清单里声明了 Per-Monitor V2：系统会给顶层窗口发 WM_DPICHANGED，附带建议的位置、大小和新的 DPI
    internal class DpiForm : Form
    {
        private const int WmDpiChanged = 0x02E0;
        internal float Dpi = 96F;       // 窗口当前所在显示器的 DPI
        private int uiThreadId = Thread.CurrentThread.ManagedThreadId;   // 构造它的界面线程

        // 测试和截图工具用：显示窗口时不抢焦点
        internal static bool NoActivateWhenShown = false;

        protected override bool ShowWithoutActivation { get { return NoActivateWhenShown; } }

        public DpiForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            Dpi = Theme.Factor * 96F;
            Font = Theme.Font(9f);
        }

        // 在界面线程上执行；退出过程中静默放弃。窗体还没创建句柄时后台线程不去碰它（会把句柄建在错误的线程上）
        protected void Ui(MethodInvoker d)
        {
            if (IsDisposed || Disposing) return;
            if (Thread.CurrentThread.ManagedThreadId == uiThreadId) { d(); return; }
            if (!IsHandleCreated) return;
            try { BeginInvoke(d); }
            catch (InvalidOperationException) { }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (Theme.Simulate) return;
            // 窗口落在哪块屏幕上，就按哪块屏幕的 DPI 排版（混合 DPI 的多显示器环境）
            float d = 0F;
            try { using (Graphics g = CreateGraphics()) d = g.DpiX; } catch { }
            if (d > 0 && Math.Abs(d - Dpi) > 0.5f)
            {
                float old = Dpi;
                Dpi = d;
                OnDpiChanged(old, d, Rectangle.Empty);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmDpiChanged)
            {
                float next = (float)(m.WParam.ToInt64() & 0xFFFF);
                Native.Rect r = (Native.Rect)Marshal.PtrToStructure(m.LParam, typeof(Native.Rect));
                base.WndProc(ref m);
                if (next >= 48 && Math.Abs(next - Dpi) > 0.5f)
                {
                    float old = Dpi;
                    Dpi = next;
                    OnDpiChanged(old, next, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
                }
                return;
            }
            base.WndProc(ref m);
        }

        // DPI 变了：更新缩放比例。suggested 是系统建议的窗口矩形（物理像素），为空时按比例换算当前大小
        protected virtual void OnDpiChanged(float oldDpi, float newDpi, Rectangle suggested)
        {
            Theme.SetFactor(newDpi / 96F);
            if (!suggested.IsEmpty)
            {
                Bounds = suggested;
            }
            else
            {
                float k = newDpi / oldDpi;
                Size = new Size(Math.Max(1, (int)Math.Round(Width * k)), Math.Max(1, (int)Math.Round(Height * k)));
            }
        }
    }
}
