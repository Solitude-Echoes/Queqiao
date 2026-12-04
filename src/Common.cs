using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Queqiao
{
    // 两个程序共用的小工具：提示框、外部命令、日志、界面辅助、网卡与子网计算

    internal class NicItem
    {
        public string Alias;
        public string Description;
        public NicItem(string a, string d) { Alias = a; Description = d; }
        public override string ToString() { return Alias + "  |  " + Description; }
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
    }

    internal static class Qq
    {
        // 界面按 96 DPI 设计；测试时改小这个值即可模拟高分屏缩放
        internal static float DesignDpi = 96F;

        internal static Label Label(string text, int x, int y, int w, int h)
        {
            Label l = new Label();
            l.Text = text;
            l.SetBounds(x, y, w, h);
            return l;
        }

        internal static Button Button(string text, int x, int y, int w, int h, EventHandler onClick)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, h);
            if (onClick != null) b.Click += onClick;
            return b;
        }

        internal static TextBox TextBox(int x, int y, int w)
        {
            TextBox t = new TextBox();
            t.SetBounds(x, y, w, 24);
            return t;
        }

        // 按 DPI 缩放窗体和控件。必须在所有控件加入之后调用才生效（与设计器生成的顺序一致）。
        internal static void EnableDpiScaling(Form form)
        {
            form.AutoScaleDimensions = new SizeF(DesignDpi, DesignDpi);
            form.AutoScaleMode = AutoScaleMode.Dpi;
        }

        // 窗口比屏幕工作区还大（高分屏的小尺寸笔记本）时压缩到工作区，由 AutoScroll 提供滚动条
        internal static void ClampToScreen(Form form)
        {
            Rectangle wa = Screen.FromControl(form).WorkingArea;
            Size min = form.MinimumSize;
            if (min.Width > wa.Width) min.Width = wa.Width;
            if (min.Height > wa.Height) min.Height = wa.Height;
            form.MinimumSize = min;
            if (form.Height > wa.Height) { form.Top = wa.Top; form.Height = wa.Height; }
            if (form.Width > wa.Width) { form.Left = wa.Left; form.Width = wa.Width; }
        }

        // OpenSSH 要求私钥类文件只有属主/SYSTEM/管理员可访问，否则直接拒绝使用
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

    // 支持 DPI 缩放的窗体基类
    internal class DpiForm : Form
    {
        private Size scrollMin = Size.Empty;
        private int uiThreadId = Thread.CurrentThread.ManagedThreadId;

        // 设计尺寸（96 DPI）下需要滚动才能看全的最小区域。AutoScrollMinSize 不会随 DPI 自动缩放，这里补上
        internal Size DesignScrollMin
        {
            set { scrollMin = value; AutoScrollMinSize = value; }
        }

        protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
        {
            base.ScaleControl(factor, specified);
            if (scrollMin != Size.Empty)
                AutoScrollMinSize = new Size((int)Math.Round(scrollMin.Width * factor.Width), (int)Math.Round(scrollMin.Height * factor.Height));
        }

        // 在界面线程上执行；退出过程中静默放弃。窗体还没创建句柄时后台线程不去碰它
        protected void Ui(MethodInvoker d)
        {
            if (IsDisposed || Disposing) return;
            if (Thread.CurrentThread.ManagedThreadId == uiThreadId) { d(); return; }
            if (!IsHandleCreated) return;
            try { BeginInvoke(d); }
            catch (InvalidOperationException) { }
        }
    }
}
