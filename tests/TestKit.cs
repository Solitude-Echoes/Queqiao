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
    }
}
