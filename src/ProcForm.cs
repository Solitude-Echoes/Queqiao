using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Queqiao;

namespace QueqiaoA
{
    // 进程分析：选一个正在运行的程序，列出它的 TCP 连接和对应的域名，一键生成规则；
    // 或把程序加入 TUN 进程列表。界面按 96 DPI 设计（900 × 648）
    internal class ProcForm : DpiForm
    {
        internal List<Rule> NewRules = new List<Rule>();
        internal List<string> TunProcs;
        internal bool TunChanged;

        private List<Rule> existing;
        private TextBox txtFilter;
        private ListView lvProc, lvConn;
        private ListBox lstTun;
        private Card tunCard;
        private FlatButton btnRefresh, btnAddRules, btnAddTun, btnPick, btnRemove, btnClose;
        private Label lblStatus, lblProcTitle, lblConnTitle, lblTunHint, lblFilter;
        private List<ProcEntry> procs = new List<ProcEntry>();
        private Dictionary<string, string> dns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private int selectedPid;
        private int busy;

        internal ProcForm(List<Rule> existingRules, List<string> tunProcs)
        {
            existing = existingRules;
            TunProcs = new List<string>(tunProcs);
            Text = "进程分析 - 选程序，看它的连接，加入隧道";
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Theme.Bg;
            Icon = AppIcon.Large;

            lblProcTitle = MkLabel("正在运行的程序", 12, 14, 112, Theme.Sub);
            lblFilter = MkLabel("筛选", 132, 14, 36, Theme.Sub);
            txtFilter = new TextBox(); txtFilter.BorderStyle = BorderStyle.FixedSingle; txtFilter.BackColor = Theme.InputBg;
            txtFilter.SetBounds(Theme.S(170), Theme.S(16), Theme.S(142), Theme.S(24));
            Controls.Add(txtFilter);
            txtFilter.TextChanged += delegate { FillProcs(); };

            lvProc = MkList(12, 46, 400, 392);
            lvProc.Columns.Add("进程", 120);
            lvProc.Columns.Add("PID", 56);
            lvProc.Columns.Add("路径", 224);
            lvProc.SelectedIndexChanged += delegate { OnProcSelected(); };

            lvConn = MkList(424, 46, 464, 392);
            lvConn.Columns.Add("远端地址", 130);
            lvConn.Columns.Add("端口", 56);
            lvConn.Columns.Add("状态", 80);
            lvConn.Columns.Add("域名（来自系统 DNS 缓存）", 192);
            lblConnTitle = MkLabel("该程序的 TCP 连接（可多选；不选表示全部）", 424, 20, 464, Theme.Sub);

            btnRefresh = MkButton("刷新", 12, 448, 80, 30, false, delegate { RefreshAll(); });
            btnAddRules = MkButton("生成域名规则", 424, 448, 140, 30, true, delegate { AddRules(); });
            btnClose = MkButton("关闭", 788, 448, 100, 30, false, delegate { Close(); });
            Controls.Add(btnRefresh);
            Controls.Add(btnAddRules);
            Controls.Add(btnClose);

            tunCard = new Card();
            tunCard.Title = "TUN 进程列表（程序所在目录下的所有程序都走隧道，不必知道它们连哪些域名）";
            tunCard.SetBounds(Theme.S(12), Theme.S(490), Theme.S(876), Theme.S(146));
            Controls.Add(tunCard);
            lstTun = new ListBox();
            lstTun.BorderStyle = BorderStyle.FixedSingle;
            lstTun.BackColor = Theme.InputBg;
            lstTun.HorizontalScrollbar = true;
            tunCard.Controls.Add(lstTun);
            btnAddTun = MkButton("加入选中进程", 0, 52, 140, 30, false, delegate { AddTun(); });
            tunCard.Controls.Add(btnAddTun);
            btnPick = MkButton("选择程序文件…", 0, 86, 140, 30, false, delegate { PickTun(); });
            tunCard.Controls.Add(btnPick);
            btnRemove = MkButton("移除", 0, 52, 132, 30, false, delegate { RemoveTun(); });
            tunCard.Controls.Add(btnRemove);
            lblTunHint = MkLabel("只加主程序即可，同目录下的子进程会自动跟随。", 0, 120, 300, Theme.Sub);
            tunCard.Controls.Add(lblTunHint);

            lblStatus = MkLabel("正在读取进程列表…", 100, 452, 320, Theme.Sub);
            ApplyFonts();
            LayoutAll();
            FillTun();
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                DialogResult = NewRules.Count > 0 || TunChanged ? DialogResult.OK : DialogResult.Cancel;
            };
            RefreshAll();
        }

        private Label MkLabel(string text, int x, int y, int w, Color color)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = color;
            l.BackColor = BackColor;
            l.AutoSize = false;
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.UseMnemonic = false;
            l.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(26));
            Controls.Add(l);
            return l;
        }

        private ListView MkList(int x, int y, int w, int h)
        {
            ListView lv = new ListView();
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.HideSelection = false;
            lv.BorderStyle = BorderStyle.FixedSingle;
            lv.BackColor = Color.White;
            lv.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(h));
            Controls.Add(lv);
            return lv;
        }

        private FlatButton MkButton(string text, int x, int y, int w, int h, bool primary, EventHandler onClick)
        {
            FlatButton b = new FlatButton();
            b.Text = text;
            b.Primary = primary;
            b.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(h));
            b.Click += onClick;
            return b;
        }

        private void ApplyFonts()
        {
            Font f = Theme.Font(9f);
            foreach (Control c in Controls) if (c is Label) c.Font = f;
            txtFilter.Font = f;
            lvProc.Font = f;
            lvConn.Font = f;
            lstTun.Font = f;
            btnRefresh.Font = f;
            btnAddRules.Font = Theme.Font(9.5f, FontStyle.Bold);
            btnClose.Font = f;
            btnAddTun.Font = f;
            btnPick.Font = f;
            btnRemove.Font = f;
            lblTunHint.Font = Theme.Font(8.5f);
            tunCard.ApplyFont();
        }

        private void LayoutAll()
        {
            Size min = new Size(Theme.S(916), Theme.S(687));
            if (Width < min.Width || Height < min.Height) Size = new Size(Math.Max(Width, min.Width), Math.Max(Height, min.Height));
            MinimumSize = min;
            int w = ClientSize.Width;
            lblProcTitle.SetBounds(Theme.S(12), Theme.S(14), Theme.S(112), Theme.S(26));
            lblFilter.SetBounds(Theme.S(132), Theme.S(14), Theme.S(36), Theme.S(26));
            txtFilter.SetBounds(Theme.S(170), Theme.S(16), Theme.S(142), txtFilter.Height);
            int lvH = Theme.S(392);
            lvProc.SetBounds(Theme.S(12), Theme.S(46), Theme.S(400), lvH);
            lvConn.SetBounds(Theme.S(424), Theme.S(46), Math.Max(Theme.S(200), w - Theme.S(424) - Theme.S(12)), lvH);
            // 列宽同样按 DPI 换算，最后一列吃掉剩余的宽度
            lvProc.Columns[0].Width = Theme.S(120);
            lvProc.Columns[1].Width = Theme.S(56);
            lvProc.Columns[2].Width = Math.Max(50, lvProc.ClientRectangle.Width - Theme.S(120) - Theme.S(56) - Theme.S(6));
            lvConn.Columns[0].Width = Theme.S(130);
            lvConn.Columns[1].Width = Theme.S(56);
            lvConn.Columns[2].Width = Theme.S(80);
            lvConn.Columns[3].Width = Math.Max(50, lvConn.ClientRectangle.Width - Theme.S(130 + 56 + 80) - Theme.S(6));
            lblConnTitle.SetBounds(Theme.S(424), Theme.S(14), lvConn.Width, Theme.S(26));
            int by = Theme.S(46) + lvH + Theme.S(10);
            btnRefresh.SetBounds(Theme.S(12), by, Theme.S(80), Theme.S(30));
            lblStatus.SetBounds(Theme.S(100), by, Theme.S(316), Theme.S(30));
            btnAddRules.SetBounds(Theme.S(424), by, Theme.S(140), Theme.S(30));
            btnClose.SetBounds(w - Theme.S(12) - Theme.S(100), by, Theme.S(100), Theme.S(30));
            tunCard.SetBounds(Theme.S(12), by + Theme.S(42), Math.Max(Theme.S(400), w - Theme.S(24)), Theme.S(146));
            int cw = tunCard.Width;
            lstTun.SetBounds(Theme.S(18), Theme.S(50), Math.Max(Theme.S(100), cw - Theme.S(18) - Theme.S(292)), Theme.S(86));
            btnAddTun.SetBounds(cw - Theme.S(18) - Theme.S(280), Theme.S(50), Theme.S(140), Theme.S(30));
            btnPick.SetBounds(cw - Theme.S(18) - Theme.S(280), Theme.S(84), Theme.S(140), Theme.S(30));
            btnRemove.SetBounds(cw - Theme.S(18) - Theme.S(132), Theme.S(50), Theme.S(132), Theme.S(30));
            lblTunHint.SetBounds(cw - Theme.S(18) - Theme.S(280), Theme.S(118), Theme.S(280), Theme.S(24));
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (tunCard != null) LayoutAll();
        }

        protected override void OnDpiChanged(float oldDpi, float newDpi, Rectangle suggested)
        {
            base.OnDpiChanged(oldDpi, newDpi, suggested);
            ApplyFonts();
            LayoutAll();
        }

        // ---------- 数据 ----------

        private void SetStatus(string s) { lblStatus.Text = s; }

        // 进程列表和 DNS 缓存都在后台读（后者要调 PowerShell，一两秒）
        private void RefreshAll()
        {
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
            SetStatus("正在读取进程列表和 DNS 缓存…");
            btnRefresh.Enabled = false;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<ProcEntry> p = null;
                Dictionary<string, string> d = null;
                Exception error = null;
                try
                {
                    p = ProcInfo.ProcessLister();
                    d = ProcInfo.DnsCacheLister();
                }
                catch (Exception ex) { error = ex; }
                List<ProcEntry> procs2 = p;
                Dictionary<string, string> dns2 = d;
                Ui(delegate
                {
                    Interlocked.Exchange(ref busy, 0);
                    btnRefresh.Enabled = true;
                    if (error != null) { SetStatus("读取失败: " + error.Message); return; }
                    procs = procs2;
                    dns = dns2;
                    FillProcs();
                    SetStatus("共 " + procs.Count + " 个程序；DNS 缓存 " + dns.Count + " 条（刚用过的域名才在缓存里，可以先让目标程序联网一次再刷新）。");
                });
            });
        }

        private void FillProcs()
        {
            string filter = txtFilter.Text.Trim().ToLowerInvariant();
            int keep = selectedPid;
            lvProc.BeginUpdate();
            lvProc.Items.Clear();
            foreach (ProcEntry e in procs)
            {
                if (filter.Length > 0 && e.Name.ToLowerInvariant().IndexOf(filter, StringComparison.Ordinal) < 0
                    && e.Path.ToLowerInvariant().IndexOf(filter, StringComparison.Ordinal) < 0) continue;
                ListViewItem it = new ListViewItem(e.Name);
                it.SubItems.Add(e.Pid.ToString());
                it.SubItems.Add(e.Path);
                it.Tag = e;
                if (e.Pid == keep) it.Selected = true;
                lvProc.Items.Add(it);
            }
            lvProc.EndUpdate();
        }

        private void OnProcSelected()
        {
            if (lvProc.SelectedItems.Count == 0) return;
            ProcEntry e = lvProc.SelectedItems[0].Tag as ProcEntry;
            if (e == null) return;
            selectedPid = e.Pid;
            int pid = e.Pid;
            lvConn.Items.Clear();
            ListViewItem wait = new ListViewItem("正在分析…");
            wait.SubItems.Add(""); wait.SubItems.Add(""); wait.SubItems.Add("");
            lvConn.Items.Add(wait);
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<TcpConn> mine;
                try { mine = ProcInfo.TcpLister().FindAll(delegate(TcpConn c) { return c.Pid == pid; }); }
                catch { mine = new List<TcpConn>(); }
                Dictionary<string, string> map = dns;
                Ui(delegate
                {
                    if (selectedPid != pid) return;      // 用户已经换了别的程序
                    lvConn.BeginUpdate();
                    lvConn.Items.Clear();
                    HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (TcpConn c in mine)
                    {
                        if (c.State == TcpState.Listen) continue;
                        string key = c.RemoteIp + ":" + c.RemotePort;
                        if (!seen.Add(key)) continue;
                        string domain;
                        if (ProcInfo.IsLocalTarget(c.RemoteIp)) domain = "（内网 / 本机目标）";
                        else if (!map.TryGetValue(c.RemoteIp, out domain) || domain.IndexOf('*') >= 0 || domain.Length == 0) domain = "（缓存里没有：直连 IP 或已过期）";
                        ListViewItem it = new ListViewItem(c.RemoteIp);
                        it.SubItems.Add(c.RemotePort.ToString());
                        it.SubItems.Add(StateText(c.State));
                        it.SubItems.Add(domain);
                        it.Tag = c;
                        lvConn.Items.Add(it);
                    }
                    if (lvConn.Items.Count == 0)
                    {
                        ListViewItem none = new ListViewItem("（这个程序目前没有对外 TCP 连接）");
                        none.SubItems.Add(""); none.SubItems.Add(""); none.SubItems.Add("");
                        lvConn.Items.Add(none);
                    }
                    lvConn.EndUpdate();
                });
            });
        }

        private static string StateText(TcpState s)
        {
            switch (s)
            {
                case TcpState.Established: return "已连接";
                case TcpState.SynSent: return "正在连接";
                case TcpState.CloseWait: return "等待关闭";
                case TcpState.FinWait1: return "正在关闭";
                case TcpState.FinWait2: return "正在关闭";
                case TcpState.TimeWait: return "已关闭";
                default: return s.ToString();
            }
        }

        // 下一个没被规则占用的回环地址 127.0.0.N
        private string NextLoopback()
        {
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Rule r in existing) used.Add(r.LocalIp);
            for (int n = 2; n <= 250; n++)
            {
                string cand = "127.0.0." + n;
                if (!used.Contains(cand)) return cand;
            }
            return null;
        }

        private void AddRules()
        {
            List<ListViewItem> target = new List<ListViewItem>();
            foreach (ListViewItem it in lvConn.SelectedItems) target.Add(it);
            if (target.Count == 0) foreach (ListViewItem it in lvConn.Items) target.Add(it);
            int added = 0, skipDup = 0, skipLocal = 0, skipNoDomain = 0, bad = 0;
            foreach (ListViewItem it in target)
            {
                TcpConn c = it.Tag as TcpConn;
                if (c == null) continue;
                if (ProcInfo.IsLocalTarget(c.RemoteIp)) { skipLocal++; continue; }
                string domain;
                if (!dns.TryGetValue(c.RemoteIp, out domain)) { skipNoDomain++; continue; }
                domain = domain.Trim().ToLowerInvariant();
                if (domain.IndexOf('*') >= 0 || domain.Length == 0) { skipNoDomain++; continue; }
                bool dup = false;
                foreach (Rule r in existing) if (r.Host == domain && r.RemotePort == c.RemotePort) { dup = true; break; }
                if (dup) { skipDup++; continue; }
                string lip = NextLoopback();
                if (lip == null) break;
                try { RuleTable.Parse(domain, lip, c.RemotePort.ToString(), c.RemotePort.ToString()); }
                catch (Exception) { bad++; continue; }
                Rule nr = new Rule(domain, lip, c.RemotePort, c.RemotePort);
                existing.Add(nr);
                NewRules.Add(nr);
                added++;
            }
            string msg = "已生成 " + added + " 条规则。";
            if (skipDup > 0) msg += "\r\n已有同样规则: " + skipDup;
            if (skipLocal > 0) msg += "\r\n内网 / 本机目标，不需要走隧道: " + skipLocal;
            if (skipNoDomain > 0) msg += "\r\n没有对应域名（直连 IP，或 DNS 缓存里没有）: " + skipNoDomain;
            if (bad > 0) msg += "\r\n域名格式无法用作规则: " + bad;
            if (added > 0) msg += "\r\n\r\n关闭本窗口后点「停止」再「启动鹊桥」，然后重新打开那个程序。";
            if (skipNoDomain > 0 && added == 0) msg += "\r\n\r\n提示：直连 IP 的程序可以改用 TUN 进程模式（下面加入列表即可）。";
            SetStatus("已生成 " + added + " 条规则");
            Msg.Info(msg, "进程分析");
        }

        private string SelectedProcessPath()
        {
            if (lvProc.SelectedItems.Count == 0) return null;
            ProcEntry e = lvProc.SelectedItems[0].Tag as ProcEntry;
            if (e == null || e.Path.Length == 0) return null;
            return e.Path;
        }

        private void AddTun()
        {
            string path = SelectedProcessPath();
            if (path == null) { Msg.Warn("请先在左边选中一个程序（系统进程取不到路径，无法加入）。", "进程分析"); return; }
            foreach (string p in TunProcs)
                if (p.Equals(path, StringComparison.OrdinalIgnoreCase)) { Msg.Warn("这个程序已经在 TUN 列表里了。", "进程分析"); return; }
            TunProcs.Add(path);
            TunChanged = true;
            FillTun();
            SetStatus("已加入 TUN 列表（现在 " + TunProcs.Count + " 个程序）");
        }

        private void PickTun()
        {
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = "程序|*.exe|所有文件|*.*";
            d.Title = "选择要走隧道的程序（按它所在的整个目录匹配）";
            if (d.ShowDialog(this) != DialogResult.OK) return;
            foreach (string p in TunProcs)
                if (p.Equals(d.FileName, StringComparison.OrdinalIgnoreCase)) { Msg.Warn("这个程序已经在 TUN 列表里了。", "进程分析"); return; }
            TunProcs.Add(d.FileName);
            TunChanged = true;
            FillTun();
        }

        private void RemoveTun()
        {
            int i = lstTun.SelectedIndex;
            if (i < 0 || i >= TunProcs.Count) return;
            TunProcs.RemoveAt(i);
            TunChanged = true;
            FillTun();
        }

        // 列表里显示目录名（匹配是按目录做的），加注释说明
        private void FillTun()
        {
            lstTun.BeginUpdate();
            lstTun.Items.Clear();
            foreach (string p in TunProcs)
            {
                string dir;
                try { dir = Directory.Exists(p) ? p.TrimEnd('\\') : Path.GetDirectoryName(p); }
                catch { dir = p; }
                lstTun.Items.Add((dir ?? p) + "\\    （" + Path.GetFileName(p) + "）");
            }
            lstTun.EndUpdate();
        }
    }
}
