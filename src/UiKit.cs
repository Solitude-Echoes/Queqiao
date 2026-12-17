using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Queqiao
{
    // 仪表盘风格的基础控件和窗口外壳：深色侧栏 + 若干页面，每页由若干圆角卡片组成。
    // A、B 两个角色的主窗口都从 ShellForm 派生。坐标一律按 96 DPI 设计，经 Theme.S() 换算

    // 圆角白底卡片，顶部一行标题
    internal class Card : Panel
    {
        private Label title;
        private string titleText = "";

        internal Card()
        {
            BackColor = Color.White;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint, true);
            title = new Label();
            title.BackColor = Color.White;
            title.ForeColor = Theme.Text;
            title.AutoSize = false;
            title.TextAlign = ContentAlignment.MiddleLeft;
            title.UseMnemonic = false;
            Controls.Add(title);
        }

        internal string Title { get { return titleText; } set { titleText = value ?? ""; title.Text = titleText; } }

        internal void ApplyFont() { title.Font = Theme.Font(10.5f, FontStyle.Bold); }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Region = new Region(Theme.Round(new Rectangle(0, 0, Width, Height), Theme.S(10)));
            title.SetBounds(Theme.S(18), Theme.S(12), Math.Max(1, Width - Theme.S(36)), Theme.S(26));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen pen = new Pen(Theme.Border))
            using (GraphicsPath p = Theme.Round(new Rectangle(0, 0, Width - 1, Height - 1), Theme.S(10)))
                e.Graphics.DrawPath(pen, p);
        }
    }

    // 自绘按钮：普通 / 主操作 / 危险三种外观
    internal class FlatButton : Button
    {
        internal int Kind;              // 0 普通，1 主操作，2 危险
        private bool hover, press;

        internal FlatButton()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            UseMnemonic = false;
        }

        internal bool Primary { set { Kind = value ? 1 : 0; Invalidate(); } }
        internal bool Danger { set { Kind = value ? 2 : Kind; Invalidate(); } }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = press = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); press = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); press = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color fill, text;
            if (!Enabled) { fill = Color.FromArgb(236, 238, 242); text = Color.FromArgb(168, 174, 184); }
            else if (Kind == 1) { fill = press ? Theme.PrimaryDark : hover ? Color.FromArgb(55, 116, 240) : Theme.Primary; text = Color.White; }
            else if (Kind == 2) { fill = press ? Color.FromArgb(244, 218, 218) : hover ? Color.FromArgb(253, 230, 230) : Color.FromArgb(254, 240, 240); text = Theme.Danger; }
            else { fill = press ? Color.FromArgb(230, 234, 241) : hover ? Color.FromArgb(243, 246, 250) : Color.White; text = Theme.Text; }
            using (GraphicsPath p = Theme.Round(r, Theme.S(7)))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                if (Kind == 0) using (Pen pen = new Pen(Theme.Border)) g.DrawPath(pen, p);
            }
            TextRenderer.DrawText(g, Text, Font, r, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    // 侧栏里的导航按钮
    internal class NavButton : Control
    {
        private bool selected, hover;

        internal NavButton()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        internal bool Selected { get { return selected; } set { if (selected == value) return; selected = value; Invalidate(); } }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (selected)
            {
                using (GraphicsPath p = Theme.Round(r, Theme.S(8)))
                using (SolidBrush b = new SolidBrush(Theme.SidebarSel)) g.FillPath(b, p);
                using (SolidBrush bar = new SolidBrush(Theme.Primary)) g.FillRectangle(bar, Theme.S(0), Theme.S(11), Theme.S(4), Math.Max(1, Height - Theme.S(22)));
            }
            else if (hover)
            {
                using (GraphicsPath p = Theme.Round(r, Theme.S(8)))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(34, 44, 62))) g.FillPath(b, p);
            }
            Rectangle textRect = new Rectangle(Theme.S(16), 0, Math.Max(1, Width - Theme.S(22)), Height);
            TextRenderer.DrawText(g, Text, Font, textRect, selected ? Color.White : Theme.SidebarText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    // 标题栏右侧的状态圆点；运行中带呼吸效果
    internal class StatusDot : Control
    {
        private Timer timer;
        private int phase;
        private bool pulse;

        internal StatusDot()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        internal Color StateColor = Theme.Sub;

        internal bool Pulse { set { if (pulse == value) return; pulse = value; if (pulse) { EnsureTimer(); timer.Start(); } else if (timer != null) timer.Stop(); Invalidate(); } }

        private void EnsureTimer()
        {
            if (timer != null) return;
            timer = new Timer();
            timer.Interval = 45;
            timer.Tick += delegate(object s, EventArgs e) { phase = (phase + 1) % 80; if (!IsDisposed) Invalidate(); };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int d = Math.Max(2, Math.Min(Width, Height) - Theme.S(2));
            int x = (Width - d) / 2, y = (Height - d) / 2;
            if (pulse)
            {
                // 光晕：亮度随相位在 20% 到 90% 之间起伏
                int a = (int)(40 + 170 * (0.5 + 0.5 * Math.Sin(phase * Math.PI / 40)));
                using (SolidBrush glow = new SolidBrush(Color.FromArgb(Math.Min(150, a), StateColor)))
                    g.FillEllipse(glow, x - Theme.S(3), y - Theme.S(3), d + Theme.S(6), d + Theme.S(6));
            }
            using (SolidBrush b = new SolidBrush(StateColor)) g.FillEllipse(b, x, y, d, d);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && timer != null) { timer.Stop(); timer.Dispose(); timer = null; }
            base.Dispose(disposing);
        }
    }

    // 运行状态环：停止 / 启动中 / 运行中 / 重连中
    internal class ActivityRing : Control
    {
        internal enum RingState { Stopped, Starting, Running, Reconnecting }

        private Timer timer;
        private int angle;
        private RingState mode;

        internal ActivityRing()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
        }

        internal RingState Mode
        {
            get { return mode; }
            set
            {
                if (mode == value) return;
                mode = value;
                bool animate = mode == RingState.Starting || mode == RingState.Reconnecting || mode == RingState.Running;
                if (animate) { if (timer == null) { timer = new Timer(); timer.Interval = 40; timer.Tick += delegate(object s, EventArgs e) { angle = (angle + (mode == RingState.Running ? 1 : 6)) % 360; if (!IsDisposed) Invalidate(); }; } timer.Start(); }
                else if (timer != null) timer.Stop();
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = Theme.S(8), thick = Math.Max(3, Theme.S(7));
            Rectangle outer = new Rectangle(pad, pad, Math.Max(1, Width - pad * 2), Math.Max(1, Height - pad * 2));
            Color c = mode == RingState.Running ? Theme.Success : (mode == RingState.Starting || mode == RingState.Reconnecting) ? Theme.Warning : Color.FromArgb(214, 219, 226);
            using (Pen track = new Pen(Color.FromArgb(232, 235, 240), thick)) g.DrawEllipse(track, outer);
            using (Pen arc = new Pen(c, thick))
            {
                arc.StartCap = LineCap.Round;
                arc.EndCap = LineCap.Round;
                if (mode == RingState.Running) g.DrawEllipse(arc, outer);
                else if (mode == RingState.Starting) g.DrawArc(arc, outer, angle, 100);
                else if (mode == RingState.Reconnecting) g.DrawArc(arc, outer, angle, 250);
            }
            // 中心的圆点：运行中实心，其余空心
            int dot = Math.Max(3, Theme.S(14));
            Rectangle inner = new Rectangle(Width / 2 - dot / 2, Height / 2 - dot / 2, dot, dot);
            if (mode == RingState.Running) using (SolidBrush b = new SolidBrush(Theme.Success)) g.FillEllipse(b, inner);
            else using (Pen p = new Pen(c, Math.Max(2, Theme.S(3)))) g.DrawEllipse(p, inner);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && timer != null) { timer.Stop(); timer.Dispose(); timer = null; }
            base.Dispose(disposing);
        }
    }

    // 折线图：保存最近 60 个采样点
    internal class Sparkline : Control
    {
        private const int Points = 60;
        private float[] values = new float[Points];
        private int head;

        internal Sparkline()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
        }

        internal void Push(float v)
        {
            values[head] = v < 0 || float.IsInfinity(v) ? 0 : v;
            head = (head + 1) % Points;
            if (!IsDisposed) Invalidate();
        }

        internal void Clear() { Array.Clear(values, 0, Points); head = 0; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle plot = new Rectangle(Theme.S(4), Theme.S(6), Math.Max(1, Width - Theme.S(8)), Math.Max(1, Height - Theme.S(14)));
            using (Pen grid = new Pen(Color.FromArgb(236, 239, 243)))
                for (int i = 1; i <= 3; i++) g.DrawLine(grid, plot.Left, plot.Top + plot.Height * i / 4, plot.Right, plot.Top + plot.Height * i / 4);
            float max = 1F;
            foreach (float v in values) if (v > max) max = v;
            PointF[] pts = new PointF[Points];
            for (int i = 0; i < Points; i++)
            {
                float v = values[(head + i) % Points];
                pts[i] = new PointF(plot.Left + plot.Width * i / (Points - 1f), plot.Bottom - plot.Height * (v / max));
            }
            using (GraphicsPath area = new GraphicsPath())
            {
                area.AddLines(pts);
                area.AddLine(pts[Points - 1].X, plot.Bottom, pts[0].X, plot.Bottom);
                area.CloseFigure();
                using (LinearGradientBrush b = new LinearGradientBrush(plot, Color.FromArgb(70, Theme.Primary), Color.FromArgb(0, Theme.Primary), LinearGradientMode.Vertical))
                    g.FillPath(b, area);
            }
            using (Pen line = new Pen(Theme.Primary, Math.Max(1.5F, Theme.S(2) * 0.75F))) g.DrawLines(line, pts);
        }
    }

    // 窗口外壳：左侧深色导航栏，上方标题栏，右侧内容区按页切换
    internal abstract class ShellForm : DpiForm
    {
        private class FontSpec { public Control c; public float size; public FontStyle style; public bool mono; }

        private Panel sidebar, host;
        private Label lblLogo, lblSub, lblVer, lblPageTitle, lblHead;
        private StatusDot dot;
        private List<Panel> pages = new List<Panel>();
        private List<NavButton> navs = new List<NavButton>();
        private List<string> titles = new List<string>();
        private List<FontSpec> specs = new List<FontSpec>();
        // 每个控件在 96 DPI 下的设计坐标：排版和缩放时都从这里换算，控件不会停在创建时的位置上
        private Dictionary<Control, Rectangle> design = new Dictionary<Control, Rectangle>();
        private Size minContent, defaultContent;
        private bool layoutBusy, built;
        private int current;

        protected ShellForm(string roleLine, string versionLine, Size minContent, Size defaultContent)
        {
            this.minContent = minContent;
            this.defaultContent = defaultContent;
            Text = "鹊桥 Queqiao";
            BackColor = Theme.Bg;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScroll = true;
            Icon = AppIcon.Large;

            sidebar = new Panel();
            sidebar.BackColor = Theme.Sidebar;
            lblLogo = new Label(); lblLogo.Text = "鹊桥"; lblLogo.BackColor = Theme.Sidebar; lblLogo.ForeColor = Color.White;
            lblLogo.AutoSize = false; lblLogo.UseMnemonic = false;
            lblSub = new Label(); lblSub.Text = roleLine; lblSub.BackColor = Theme.Sidebar; lblSub.ForeColor = Theme.SidebarText;
            lblSub.AutoSize = false; lblSub.UseMnemonic = false;
            lblVer = new Label(); lblVer.Text = versionLine; lblVer.BackColor = Theme.Sidebar; lblVer.ForeColor = Color.FromArgb(92, 114, 140);
            lblVer.AutoSize = false; lblVer.UseMnemonic = false;
            sidebar.Controls.Add(lblLogo); sidebar.Controls.Add(lblSub); sidebar.Controls.Add(lblVer);

            lblPageTitle = new Label(); lblPageTitle.BackColor = Theme.Bg; lblPageTitle.ForeColor = Theme.Text; lblPageTitle.AutoSize = false; lblPageTitle.UseMnemonic = false;
            lblHead = new Label(); lblHead.BackColor = Theme.Bg; lblHead.ForeColor = Theme.Sub; lblHead.AutoSize = false; lblHead.TextAlign = ContentAlignment.MiddleRight; lblHead.UseMnemonic = false;
            dot = new StatusDot();
            host = new Panel();
            host.BackColor = Theme.Bg;
            RegisterFont(lblLogo, 20f, FontStyle.Bold, false);
            RegisterFont(lblSub, 8f, FontStyle.Regular, false);
            RegisterFont(lblVer, 8f, FontStyle.Regular, false);
            RegisterFont(lblPageTitle, 15f, FontStyle.Bold, false);
            RegisterFont(lblHead, 9.5f, FontStyle.Regular, false);
        }

        // ---------- 搭建 ----------

        // 新增一个页面，返回它的容器；卡片直接放在这个容器里
        protected Panel NewPage(string title)
        {
            Panel p = new Panel();
            p.BackColor = Theme.Bg;
            pages.Add(p);
            titles.Add(title);
            host.Controls.Add(p);
            return p;
        }

        // 页面都建好之后调用：加上导航，按当前 DPI 排版，定出初始大小
        protected void FinishShell()
        {
            if (built) return;
            built = true;
            for (int i = 0; i < pages.Count; i++)
            {
                NavButton nb = new NavButton();
                nb.Text = titles[i];
                int index = i;
                nb.Click += delegate(object s, EventArgs e) { ShowPage(index); };
                navs.Add(nb);
                sidebar.Controls.Add(nb);
            }
            Controls.Add(sidebar);
            Controls.Add(lblPageTitle);
            Controls.Add(lblHead);
            Controls.Add(dot);
            Controls.Add(host);
            ApplyFonts();
            // 初始大小：客户区正好是设计尺寸换算到当前 DPI 的大小，不超过屏幕工作区（更小的屏幕靠滚动条看全）
            ClampTo(WorkingArea(), DefaultClient);
            ShowPage(0);
            LayoutAll();
        }

        // 默认的客户区大小（内容按设计尺寸铺开）
        private Size DefaultClient
        {
            get { return new Size(Theme.S(208 + 24 + defaultContent.Width + 24), Theme.S(72 + defaultContent.Height + 24)); }
        }

        // 把客户区设成想要的大小，再保证窗口外框不超过工作区。
        // 顺序是：收起滚动条 → 量边框 → 按当前比例更新最小尺寸 → 设客户区。
        //   先收滚动条：滚动条显示着的时候，客户区的读数和设置都会把滚动条占的位置算进去，窗口凭空大出一圈；
        //   先更新最小尺寸：缩放比例变小时，旧的最小尺寸会把窗口撑着缩不回去
        private void ClampTo(Rectangle wa, Size client)
        {
            ClampTo(wa, client, 1F);
        }

        // scale 是"当前客户区 → 想要的客户区"的比例（缩放比例变化时用）；不是 1 时忽略传入的 client，按比例换算
        // 诊断用：调试工具可以接上它，看窗口尺寸调整的每一步（生产代码里没人接）
        internal static Action<string> Trace = null;

        private void TraceStep(string step)
        {
            if (Trace == null) return;
            Trace(step + "  client=" + ClientSize.Width + "x" + ClientSize.Height + " outer=" + Width + "x" + Height
                + " min=" + MinimumSize.Width + "x" + MinimumSize.Height + " scrollMin=" + AutoScrollMinSize.Width + "x" + AutoScrollMinSize.Height
                + " vbar=" + VerticalScroll.Visible + " hbar=" + HorizontalScroll.Visible);
        }

        private void ClampTo(Rectangle wa, Size client, float scale)
        {
            TraceStep("ClampTo: enter");
            // 调整尺寸期间关掉 AutoScroll。窗口变小的那一刻，子控件还摆在旧位置上，有一部分会落到新客户区之外；
            // AutoScroll 一看到有控件在外面就立刻配上滚动条，而且因为客户区是显式设置的，还会把窗口撑大一个滚动条
            // 来"保住"请求的客户区。等排版把子控件放回原位，滚动条又消失，窗口却已经变大了（放大时不会这样）。
            // 注意顺序：给 AutoScrollMinSize / AutoScrollPosition 赋值会自动把 AutoScroll 重新打开，所以要先清它们，再关
            layoutBusy = true;
            AutoScrollMinSize = Size.Empty;
            AutoScrollPosition = Point.Empty;
            AutoScroll = false;
            TraceStep("ClampTo: scrolling off");
            if (scale != 1F)
                client = new Size(Math.Max(1, (int)Math.Round(ClientSize.Width * scale)), Math.Max(1, (int)Math.Round(ClientSize.Height * scale)));
            MinimumSize = MinimumFor(wa, new Size(Width - ClientSize.Width, Height - ClientSize.Height));
            TraceStep("ClampTo: minimum set, want " + client.Width + "x" + client.Height);
            ClientSize = client;
            TraceStep("ClampTo: client set");
            layoutBusy = false;
            bool clamped = Height > wa.Height || Width > wa.Width;
            if (clamped)
                Bounds = new Rectangle(wa.X, wa.Y, Math.Min(Width, wa.Width), Math.Min(Height, wa.Height));
            LayoutAll();
            // 子控件已各就各位，再打开滚动：这时只有客户区真的放不下最小内容（屏幕太小）才会出滚动条
            AutoScroll = true;
            LayoutAll();
            TraceStep(clamped ? "ClampTo: done (clamped to work area)" : "ClampTo: done");
        }

        // 最小尺寸 = 设计最小内容 + 边框和标题栏，不超过工作区。边框和标题栏占多少要用实测值：估算在高 DPI 下会偏，偏了就会多出滚动条
        private Size MinimumFor(Rectangle wa, Size nc)
        {
            return new Size(
                Math.Min(Theme.S(208 + 24 + minContent.Width + 24) + nc.Width, wa.Width),
                Math.Min(Theme.S(72 + minContent.Height + 24) + nc.Height, wa.Height));
        }

        private bool shown;

        // 窗口显示出来之后边框和标题栏的实际大小才确定：按实测值再摆一次，客户区恰好等于内容，不多出滚动条
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (shown) return;
            shown = true;
            ClampTo(WorkingArea(), DefaultClient);
        }

        internal void ShowPage(int index)
        {
            if (index < 0 || index >= pages.Count) index = 0;
            current = index;
            for (int i = 0; i < pages.Count; i++)
            {
                pages[i].Visible = i == index;
                navs[i].Selected = i == index;
            }
            lblPageTitle.Text = titles[index];
        }

        internal int CurrentPage { get { return current; } }

        // 页面的容器（测试检查排版用）
        internal int PageCount { get { return pages.Count; } }
        internal Panel PageAt(int index) { return pages[index]; }

        // 标题栏右侧的状态文字和圆点
        protected void SetHead(string text, Color color, bool pulse)
        {
            lblHead.Text = text;
            lblHead.ForeColor = color;
            dot.StateColor = color;
            dot.Pulse = pulse;
        }

        // 测试用：把"屏幕工作区"换成指定的一块，验证小屏幕上的裁剪与滚动条。为空时按真实屏幕
        internal static Rectangle? WorkingAreaOverride = null;

        // 每个页面的排版：w、h 是页面当前的像素尺寸，固定偏移用 Theme.S() 换算
        protected abstract void LayoutPage(int index, int w, int h);

        // 字体应用完之后派生类可以再处理自己的控件
        protected virtual void OnFontsApplied() { }

        // ---------- 控件工厂：坐标按 96 DPI 设计 ----------

        protected void RegisterFont(Control c, float size, FontStyle style, bool mono) { specs.Add(new FontSpec { c = c, size = size, style = style, mono = mono }); }

        protected Label MakeLabel(Control parent, string text, int x, int y, int w, Color color)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = color;
            l.BackColor = parent.BackColor;
            l.AutoSize = false;
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.UseMnemonic = false;
            l.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(26));
            design[l] = new Rectangle(x, y, w, 26);
            parent.Controls.Add(l);
            RegisterFont(l, 9f, FontStyle.Regular, false);
            return l;
        }

        protected Label MakeLabel(Control parent, string text, int x, int y, int w) { return MakeLabel(parent, text, x, y, w, Theme.Sub); }

        protected TextBox MakeText(Control parent, int x, int y, int w)
        {
            TextBox t = new TextBox();
            t.BorderStyle = BorderStyle.FixedSingle;
            t.BackColor = Theme.InputBg;
            t.ForeColor = Theme.Text;
            t.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(24));
            design[t] = new Rectangle(x, y, w, 0);      // 高度跟着字体走
            parent.Controls.Add(t);
            RegisterFont(t, 9f, FontStyle.Regular, false);
            return t;
        }

        protected ComboBox MakeCombo(Control parent, int x, int y, int w)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.BackColor = Color.White;
            c.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(24));
            design[c] = new Rectangle(x, y, w, 0);      // 高度跟着字体走
            parent.Controls.Add(c);
            RegisterFont(c, 9f, FontStyle.Regular, false);
            return c;
        }

        protected FlatButton MakeButton(Control parent, string text, int x, int y, int w, int h, bool primary, EventHandler onClick)
        {
            FlatButton b = new FlatButton();
            b.Text = text;
            b.Primary = primary;
            b.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(h));
            design[b] = new Rectangle(x, y, w, h);
            if (onClick != null) b.Click += onClick;
            parent.Controls.Add(b);
            RegisterFont(b, primary ? 9.5f : 9f, primary ? FontStyle.Bold : FontStyle.Regular, false);
            return b;
        }

        protected CheckBox MakeCheck(Control parent, string text, int x, int y, int w, EventHandler onChange)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.AutoSize = false;
            c.BackColor = parent.BackColor;
            c.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(24));
            design[c] = new Rectangle(x, y, w, 24);
            if (onChange != null) c.CheckedChanged += onChange;
            parent.Controls.Add(c);
            RegisterFont(c, 9f, FontStyle.Regular, false);
            return c;
        }

        // 按设计坐标重摆一张卡片里的全部控件（换算到当前 DPI）。派生类的排版先对每张卡片调用它，
        // 再单独调整需要跟着窗口拉伸的那几个控件——这样缩放比例变化时不会有控件停在旧位置上
        protected void Reflow(Control card)
        {
            foreach (Control c in card.Controls)
            {
                Rectangle d;
                if (!design.TryGetValue(c, out d)) continue;
                c.SetBounds(Theme.S(d.X), Theme.S(d.Y), Theme.S(d.Width), d.Height > 0 ? Theme.S(d.Height) : c.Height);
            }
        }

        protected void ApplyFonts()
        {
            foreach (FontSpec s in specs)
            {
                if (s.c == null || s.c.IsDisposed) continue;
                s.c.Font = s.mono ? Theme.Mono(s.size) : Theme.Font(s.size, s.style);
            }
            OnFontsApplied();
        }

        // ---------- 排版 ----------

        private Rectangle WorkingArea()
        {
            try
            {
                // 模拟缩放（测试、截图工具）时窗口可以比屏幕大：要的是完整的画面，不是"在这块屏幕上看起来怎样"。
                // 测试也可以指定一块"小屏幕"来验证窗口超出屏幕时的滚动条
                if (WorkingAreaOverride.HasValue) return WorkingAreaOverride.Value;
                if (Theme.Simulate) return new Rectangle(0, 0, 20000, 20000);
                if (IsHandleCreated) return Screen.FromHandle(Handle).WorkingArea;
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                // 窗口初始居中在主屏；若鼠标在另一块屏上，WinForms 的 CenterScreen 会跟着鼠标走，按那块屏算
                if (!wa.Contains(Cursor.Position))
                    foreach (Screen s in Screen.AllScreens) if (s.WorkingArea.Contains(Cursor.Position)) return s.WorkingArea;
                return wa;
            }
            catch { return new Rectangle(0, 0, 1920, 1040); }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutAll();
        }

        protected override void OnDpiChanged(float oldDpi, float newDpi, Rectangle suggested)
        {
            if (!built) { base.OnDpiChanged(oldDpi, newDpi, suggested); return; }
            Theme.SetFactor(newDpi / 96F);
            Rectangle wa = WorkingArea();
            // 位置采纳系统的建议（保证窗口还留在原来那块屏幕上）
            if (!suggested.IsEmpty) Location = suggested.Location;
            ApplyFonts();
            // 窗口还是用户原来开的那么大，整块内容按新的比例换算。
            // 比例换算放在收起滚动条之后做：DPI 一变，标题栏先变大，客户区随之缩小，这时冒出来的滚动条不能算进"原来的大小"里
            ClampTo(wa, Size.Empty, newDpi / oldDpi);
            TraceStep("OnDpiChanged: done");
        }

        // 重新摆放侧栏、标题栏和所有页面。内容区不小于设计最小尺寸，窗口更小时由滚动条补足
        protected void LayoutAll()
        {
            if (!built || layoutBusy) return;
            layoutBusy = true;
            try
            {
                int sbw = Theme.S(208);
                int left = sbw + Theme.S(24), top = Theme.S(72), pad = Theme.S(24);
                int minW = Theme.S(minContent.Width), minH = Theme.S(minContent.Height);
                int availW = Math.Max(ClientSize.Width - left - pad, minW);
                int availH = Math.Max(ClientSize.Height - top - pad, minH);
                int fullH = top + availH + pad;
                // 可滚动范围恒等于"设计最小尺寸"，不随客户区变。
                // 它一旦跟着客户区走，窗口缩小的时候就会出反馈环：WinForms 在重设尺寸的瞬间认为需要滚动条，
                // 客户区被挤小，内容跟着缩小，WinForms 又为了保住请求的客户区把窗口撑大一个滚动条
                AutoScrollMinSize = new Size(left + minW + pad, top + minH + pad);
                sidebar.SetBounds(0, 0, sbw, Math.Max(fullH, ClientSize.Height));
                lblLogo.SetBounds(Theme.S(24), Theme.S(26), sbw - Theme.S(32), Theme.S(42));
                lblSub.SetBounds(Theme.S(26), Theme.S(68), sbw - Theme.S(32), Theme.S(20));
                for (int i = 0; i < navs.Count; i++) navs[i].SetBounds(Theme.S(14), Theme.S(116 + i * 50), sbw - Theme.S(28), Theme.S(42));
                lblVer.SetBounds(Theme.S(24), Math.Max(fullH, ClientSize.Height) - Theme.S(40), sbw - Theme.S(32), Theme.S(20));
                lblPageTitle.SetBounds(left, Theme.S(22), Theme.S(400), Theme.S(36));
                dot.SetBounds(left + availW - Theme.S(268), Theme.S(32), Theme.S(14), Theme.S(14));
                lblHead.SetBounds(left + availW - Theme.S(250), Theme.S(24), Theme.S(250), Theme.S(28));
                host.SetBounds(left, top, availW, availH);
                for (int i = 0; i < pages.Count; i++)
                {
                    pages[i].SetBounds(0, 0, availW, availH);
                    LayoutPage(i, availW, availH);
                }
            }
            finally { layoutBusy = false; }
        }
    }
}
