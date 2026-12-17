using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Queqiao;

namespace QTest
{
    // 极简测试框架：断言计数 + 进程内访问私有成员 + 消息循环泵
    internal static class T
    {
        internal static int Failed, Passed;
        internal static string Root;           // 本轮测试的临时根目录
        internal static readonly List<string> Messages = new List<string>();

        internal static void Init(string root)
        {
            Root = root;
            // 所有弹窗自动应答（Yes/OK）并记录，测试不会卡在 MessageBox 上
            Msg.Handler = delegate(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
            {
                lock (Messages) Messages.Add(caption + " | " + text.Replace("\r\n", " / "));
                return buttons == MessageBoxButtons.YesNo ? DialogResult.Yes : DialogResult.OK;
            };
        }

        internal static void Section(string title)
        {
            Console.WriteLine();
            Console.WriteLine("## " + title);
        }

        internal static void Check(string name, bool ok, string detail)
        {
            if (detail == null) detail = "";
            // 通过时只留一小段细节，免得整份命令输出把日志刷满
            if (ok && detail.Length > 160) detail = detail.Substring(0, 160) + "…";
            if (!ok && detail.Length > 600) detail = detail.Substring(0, 600) + "…";
            if (ok) { Passed++; Console.WriteLine("  [PASS] " + name + (detail.Length > 0 ? "  (" + detail + ")" : "")); }
            else { Failed++; Console.WriteLine("  [FAIL] " + name + (detail.Length > 0 ? "  -- " + detail : "")); }
            Console.Out.Flush();
        }

        internal static void Check(string name, bool ok)
        {
            Check(name, ok, "");
        }

        // 进度标记：定位"卡在哪一步"用
        internal static void Note(string text)
        {
            Console.WriteLine("  .. " + text);
            Console.Out.Flush();
        }

        internal static int Finish()
        {
            Console.WriteLine();
            Console.WriteLine("== " + Passed + " passed, " + Failed + " failed ==");
            return Failed == 0 ? 0 : 1;
        }

        internal static string Scratch(string name)
        {
            string d = Path.Combine(Root, name);
            if (Directory.Exists(d)) Directory.Delete(d, true);
            Directory.CreateDirectory(d);
            return d;
        }

        // ---------- 反射：读写私有成员、调用私有方法 ----------

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        internal static object Get(object o, string name)
        {
            return o.GetType().GetField(name, Any).GetValue(o);
        }

        internal static void Set(object o, string name, object value)
        {
            o.GetType().GetField(name, Any).SetValue(o, value);
        }

        internal static object Call(object o, string method, params object[] args)
        {
            return o.GetType().GetMethod(method, Any).Invoke(o, args);
        }

        internal static object CallStatic(Type type, string method, params object[] args)
        {
            return type.GetMethod(method, Any).Invoke(null, args);
        }

        // ---------- 消息循环 ----------

        // 跑消息循环直到条件满足或超时
        internal static bool PumpUntil(Func<bool> cond, int timeoutMs)
        {
            DateTime end = DateTime.Now.AddMilliseconds(timeoutMs);
            while (DateTime.Now < end)
            {
                Application.DoEvents();
                if (cond()) return true;
                Thread.Sleep(20);
            }
            Application.DoEvents();
            return cond();
        }

        internal static void Pump(int ms)
        {
            PumpUntil(delegate { return false; }, ms);
        }

        // 把窗体画成图片（不真正显示在屏幕上）
        internal static System.Drawing.Bitmap Shot(Form f)
        {
            f.ShowInTaskbar = false;
            f.Opacity = 0;
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new System.Drawing.Point(-20000, -20000);
            f.Show();
            Application.DoEvents();
            System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, f.Width, f.Height));
            return bmp;
        }

        // 显示但不抢焦点、不进任务栏、看不见（控件有了句柄才会参与绘制，后台线程的回调也才会被处理）
        internal static void ShowHidden(Form f)
        {
            DpiForm.NoActivateWhenShown = true;
            f.ShowInTaskbar = false;
            f.Opacity = 0;
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new System.Drawing.Point(-20000, -20000);
            f.Show();
            Application.DoEvents();
        }
    }

    // 外部命令的假实现：netsh 只记录、不执行（测试不碰真实的防火墙和网卡），其余命令照常执行。
    // 防火墙规则按名字记状态：add 之后 set 才算匹配，delete 之后又不算，和真实的 netsh 一致
    internal static class FakeShell
    {
        private static readonly List<string> calls = new List<string>();
        private static readonly HashSet<string> rules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static string Joined { get { lock (calls) return string.Join("\n", calls.ToArray()); } }
        internal static int Count(string part) { lock (calls) return calls.FindAll(delegate(string c) { return c.Contains(part); }).Count; }
        internal static void Reset() { lock (calls) { calls.Clear(); rules.Clear(); } }

        // 预置一条"已经存在"的规则（不记录成一次调用）
        internal static void SeedRule(string name) { lock (calls) rules.Add(name); }

        private static string NameOf(string args)
        {
            const string key = "name=\"";
            int at = args.IndexOf(key, StringComparison.Ordinal);
            if (at < 0) return "";
            int end = args.IndexOf('"', at + key.Length);
            return end < 0 ? "" : args.Substring(at + key.Length, end - at - key.Length);
        }

        internal static Cmd.Result Run(string exe, string args, int timeoutMs)
        {
            lock (calls)
            {
                calls.Add(exe + " " + args);
                if (exe != "netsh") return Cmd.Run(exe, args, timeoutMs);
                string name = NameOf(args);
                // 和真实的 netsh 一致：匹配不到规则时退出码是 1，输出里说明没有匹配的规则
                if (args.StartsWith("advfirewall firewall delete rule"))
                {
                    bool had = rules.Remove(name);
                    return had ? new Cmd.Result { ExitCode = 0, Output = "已删除 1 规则。" }
                               : new Cmd.Result { ExitCode = 1, Output = "没有与指定标准相匹配的规则。" };
                }
                if (args.StartsWith("advfirewall firewall set rule"))
                {
                    if (!rules.Contains(name)) return new Cmd.Result { ExitCode = 1, Output = "没有与指定标准相匹配的规则。" };
                    return new Cmd.Result { ExitCode = 0, Output = "已更新 1 规则。" };
                }
                if (args.StartsWith("advfirewall firewall add rule"))
                {
                    rules.Add(name);
                    return new Cmd.Result { ExitCode = 0, Output = "确定。" };
                }
                return new Cmd.Result { ExitCode = 0, Output = "确定。" };
            }
        }
    }
}
