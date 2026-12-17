using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Queqiao;

namespace QueqiaoA
{
    // A 端主窗口的界面部分：三个页面的搭建与排版、状态与流量显示、密钥和网卡操作。
    // 会等待外部命令的操作一律放后台线程（K1），结果经 Ui() 回到界面线程
    internal partial class MainForm
    {
        private const int Pad = 16;      // 卡片之间的间距（设计尺寸）
        private Label lblLanHint, lblRulesHint, lblProcHint, lblRunHint, lblExceptHint;

        // ---------- 页面搭建 ----------

        private void BuildPageLink()
        {
            Panel page = NewPage("连接配置");

            cardLink = new Card(); cardLink.Title = "出口机（B）与密钥"; page.Controls.Add(cardLink);
            MakeLabel(cardLink, "B 地址", 18, 50, 60);
            txtServer = MakeText(cardLink, 80, 52, 150);
            MakeLabel(cardLink, "端口", 238, 50, 36);
            txtPort = MakeText(cardLink, 278, 52, 64);
            MakeLabel(cardLink, "用户", 350, 50, 36);
            txtUser = MakeText(cardLink, 390, 52, 200);
            MakeLabel(cardLink, "密钥", 18, 84, 60);
            txtKey = MakeText(cardLink, 80, 86, 200);
            btnBrowseKey = MakeButton(cardLink, "…", 0, 85, 28, 26, false, delegate { OnBrowseKey(); });
            btnGenKey = MakeButton(cardLink, "生成密钥", 0, 84, 88, 30, false, delegate { OnGenKey(); });
            btnPub = MakeButton(cardLink, "查看公钥", 0, 84, 88, 30, false, delegate { OnShowPub(); });
            btnExport = MakeButton(cardLink, "导出公钥", 0, 84, 88, 30, false, delegate { OnExportPub(); });
            btnTest = MakeButton(cardLink, "测试连接", 0, 84, 88, 30, true, delegate { OnTestSsh(); });

            cardNic = new Card(); cardNic.Title = "私有链路网卡（用网线连接 B）"; page.Controls.Add(cardNic);
            MakeLabel(cardNic, "网卡", 18, 50, 36);
            cmbNic = MakeCombo(cardNic, 58, 52, 160);
            btnRefreshNics = MakeButton(cardNic, "刷新", 0, 50, 78, 28, false, delegate { RefreshNics(); });
            MakeLabel(cardNic, "IP", 18, 84, 24);
            txtLocalIp = MakeText(cardNic, 46, 86, 96);
            MakeLabel(cardNic, "前缀", 150, 84, 36);
            txtPrefix = MakeText(cardNic, 190, 86, 40);
            btnApplyIp = MakeButton(cardNic, "应用 IP", 238, 84, 84, 28, true, delegate { OnApplyNicIp(); });
            chkAutoNic = MakeCheck(cardNic, "启动隧道时自动配置", 18, 120, 150, delegate(object s, EventArgs e)
            {
                if (loadingCfg) return;
                AppCfg.AutoNic = chkAutoNic.Checked;
                ReportSave(AppCfg.Save());
            });
            btnDhcp = MakeButton(cardNic, "恢复自动获取", 0, 118, 110, 26, false, delegate { OnApplyDhcp(cmbNic, "私有链路网卡"); });

            cardLan = new Card(); cardLan.Title = "内网网卡（外网隔离的范围）"; page.Controls.Add(cardLan);
            MakeLabel(cardLan, "网卡", 18, 50, 36);
            cmbLan = MakeCombo(cardLan, 58, 52, 160);
            btnDetectLan = MakeButton(cardLan, "自动识别", 0, 50, 78, 28, false, delegate { RefreshLan(true); });
            lblLanInfo = MakeLabel(cardLan, "IP：—", 18, 84, 300);
            chkIsolate = MakeCheck(cardLan, "隧道运行时阻断经这块网卡直接访问公网", 18, 118, 300, delegate(object s, EventArgs e)
            {
                if (loadingCfg) return;
                AppCfg.Isolate = chkIsolate.Checked;
                ReportSave(AppCfg.Save());
                OnIsolateToggled();
            });
            lblLanHint = MakeLabel(cardLan, "内网、网关和 DNS 不受影响；例外网段在「流量规则」页的高级选项里。", 18, 146, 300);

            cardTun = new Card(); cardTun.Title = "TUN 进程模式（可选组件，按程序转发任意 TCP 目标）"; page.Controls.Add(cardTun);
            chkTun = MakeCheck(cardTun, "启用 TUN 进程模式", 18, 48, 200, delegate(object s, EventArgs e)
            {
                if (loadingCfg) return;
                AppCfg.Tun = chkTun.Checked;
                ReportSave(AppCfg.Save());
                UpdateTunInfo();
            });
            btnManageTun = MakeButton(cardTun, "管理进程…", 0, 46, 120, 30, false, delegate { OnAnalyze(); });
            lblTunInfo = MakeLabel(cardTun, "", 18, 82, 500);
        }

        private void BuildPageRules()
        {
            Panel page = NewPage("流量规则");

            cardRules = new Card(); cardRules.Title = "域名 / IP 规则（写入 hosts，并建立对应的 SSH 转发）"; page.Controls.Add(cardRules);
            grid = new DataGridView();
            grid.AllowUserToAddRows = true;
            grid.AllowUserToDeleteRows = true;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.RowHeadersWidth = 28;
            grid.BackgroundColor = Color.White;
            grid.BorderStyle = BorderStyle.FixedSingle;
            grid.Columns.Add("host", "域名 / 远端主机");
            grid.Columns.Add("lip", "本地回环 IP");
            grid.Columns.Add("lport", "本地端口");
            grid.Columns.Add("rport", "远端端口");
            grid.Columns.Add("note", "说明");
            grid.Columns["host"].FillWeight = 40;
            grid.Columns["lip"].FillWeight = 20;
            grid.Columns["lport"].FillWeight = 14;
            grid.Columns["rport"].FillWeight = 14;
            grid.Columns["note"].FillWeight = 32;
            grid.Columns["note"].ReadOnly = true;      // 说明是按主机名从内置规则表里查出来的，不让人改
            // 域名靠 hosts 生效，客户端连的是「域名:远端端口」，所以本地端口必须跟着远端端口走
            grid.CellEndEdit += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.ColumnIndex != 3 && e.ColumnIndex != 0) return;
                DataGridViewRow row = grid.Rows[e.RowIndex];
                string host = Convert.ToString(row.Cells[0].Value).Trim();
                if (e.ColumnIndex == 0) row.Cells[4].Value = BuiltinRules.NoteOf(host);
                if (host.Length == 0 || !RuleTable.IsDomain(host)) return;
                row.Cells[2].Value = Convert.ToString(row.Cells[3].Value);
            };
            cardRules.Controls.Add(grid);
            btnAddRow = MakeButton(cardRules, "添加一行", 18, 0, 88, 30, false, delegate { grid.Rows.Add("", "127.0.0.9", "443", "443", ""); });
            btnDelRow = MakeButton(cardRules, "删除选中", 114, 0, 88, 30, false, delegate
            {
                List<DataGridViewRow> sel = new List<DataGridViewRow>();
                foreach (DataGridViewRow r in grid.SelectedRows) sel.Add(r);
                foreach (DataGridViewRow r in sel)
                    if (!r.IsNewRow && grid.Rows.Contains(r)) grid.Rows.Remove(r);
            });
            lblRulesHint = MakeLabel(cardRules, "每行一条转发；域名规则的本地端口必须等于远端端口。不确定某个程序连哪些域名？用下面的「分析进程…」。", 212, 0, 400);

            cardProc = new Card(); cardProc.Title = "进程分析"; page.Controls.Add(cardProc);
            lblProcHint = MakeLabel(cardProc, "选一个正在运行的程序，看它连了哪些域名：一键生成规则，或者把它加入 TUN 列表。", 18, 50, 400);
            btnAnalyze = MakeButton(cardProc, "分析进程…", 0, 48, 120, 30, true, delegate { OnAnalyze(); });

            cardAdv = new Card(); cardAdv.Title = "高级选项"; page.Controls.Add(cardAdv);
            chkSocks = MakeCheck(cardAdv, "启用 SOCKS5 代理，供支持代理的程序使用（127.0.0.1 : 端口）", 18, 48, 372, delegate(object s, EventArgs e)
            {
                if (loadingCfg) return;
                AppCfg.Socks = chkSocks.Checked;
                ReportSave(AppCfg.Save());
            });
            MakeLabel(cardAdv, "端口", 396, 48, 36);
            txtSocksPort = MakeText(cardAdv, 436, 50, 64);
            chkKeepHosts = MakeCheck(cardAdv, "停止后保持 hosts 映射（保持封锁）", 18, 80, 250, delegate(object s, EventArgs e)
            {
                if (loadingCfg) return;
                AppCfg.KeepHosts = chkKeepHosts.Checked;
                ReportSave(AppCfg.Save());
            });
            btnCleanHosts = MakeButton(cardAdv, "清理 hosts", 272, 79, 88, 28, false, delegate { OnCleanHosts(); });
            btnResetKey = MakeButton(cardAdv, "重置主机指纹", 366, 79, 110, 28, false, delegate { OnResetHostKey(); });
            MakeLabel(cardAdv, "例外网段", 18, 112, 68);
            txtIsolateExcept = MakeText(cardAdv, 90, 114, 240);
            lblExceptHint = MakeLabel(cardAdv, "外网隔离时不断开的内网网段，逗号分隔，如 203.0.113.0/24", 338, 112, 200);
            MakeLabel(cardAdv, "启动程序", 18, 144, 68);
            txtLaunchPath = MakeText(cardAdv, 90, 146, 200);
            btnBrowseLaunch = MakeButton(cardAdv, "…", 0, 145, 28, 26, false, delegate { OnBrowseLaunch(); });
        }

        private void BuildPageMonitor()
        {
            Panel page = NewPage("运行监控");

            cardRun = new Card(); cardRun.Title = "运行状态"; page.Controls.Add(cardRun);
            ring = new ActivityRing();
            cardRun.Controls.Add(ring);
            lblStatus = MakeLabel(cardRun, "已停止", 134, 50, 400, Theme.Text);
            btnStart = MakeButton(cardRun, "启动鹊桥", 134, 84, 136, 40, true, delegate { StartTunnel(); });
            btnStop = MakeButton(cardRun, "停止", 278, 84, 84, 40, false, delegate { StopTunnel(); });
            ((FlatButton)btnStop).Danger = true;
            btnStop.Enabled = false;
            btnCheck = MakeButton(cardRun, "自检", 370, 84, 84, 40, false, delegate { SelfCheck(); });
            btnLaunch = MakeButton(cardRun, "启动程序…", 462, 84, 130, 40, false, delegate { OnLaunch(); });
            lblRunHint = MakeLabel(cardRun, "隧道按启动那一刻的规则运行；改了规则、TUN 列表或高级选项后，停止再启动才会生效。", 134, 130, 400);

            cardTraffic = new Card(); cardTraffic.Title = "活动连接"; page.Controls.Add(cardTraffic);
            lblConn = MakeLabel(cardTraffic, "活动连接  —", 18, 46, 240, Theme.Text);
            lblRate = MakeLabel(cardTraffic, "隧道未运行", 268, 46, 200);
            spark = new Sparkline();
            cardTraffic.Controls.Add(spark);

            cardLog = new Card(); cardLog.Title = "日志（同时写入程序目录的 queqiao-a.log）"; page.Controls.Add(cardLog);
            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.ReadOnly = true;
            txtLog.BackColor = Theme.InputBg;
            txtLog.ForeColor = Theme.Text;
            txtLog.BorderStyle = BorderStyle.FixedSingle;
            cardLog.Controls.Add(txtLog);

            tmrWatch = new System.Windows.Forms.Timer();
            tmrWatch.Interval = 3000;
            tmrWatch.Tick += delegate(object s, EventArgs e) { WatchTick(); };
            tmrGuard = new System.Windows.Forms.Timer();
            tmrGuard.Interval = 30000;
            tmrGuard.Tick += delegate(object s, EventArgs e) { GuardTick(); };
            tmrStats = new System.Windows.Forms.Timer();
            tmrStats.Interval = 1000;
            tmrStats.Tick += delegate(object s, EventArgs e) { StatsTick(); };
        }

        protected override void OnFontsApplied()
        {
            if (grid == null) return;
            grid.Font = Theme.Font(9f);
            txtLog.Font = Theme.Mono(9f);
            lblStatus.Font = Theme.Font(13f, FontStyle.Bold);
            lblConn.Font = Theme.Font(11f, FontStyle.Bold);
            lblRate.Font = Theme.Font(9.5f);
            btnStart.Font = Theme.Font(10.5f, FontStyle.Bold);
            foreach (Card c in new Card[] { cardLink, cardNic, cardLan, cardTun, cardRules, cardProc, cardAdv, cardRun, cardTraffic, cardLog }) c.ApplyFont();
            if (tray != null && tray.ContextMenuStrip != null) tray.ContextMenuStrip.Font = Theme.Font(9f);
        }

        protected override void LayoutPage(int index, int w, int h)
        {
            int pad = Theme.S(Pad);
            if (index == 0)
            {
                cardLink.SetBounds(0, 0, w, Theme.S(128));
                Reflow(cardLink);
                // 「出口机与密钥」：按钮靠右排，密钥框占掉剩下的宽度
                int r = w - Theme.S(18);
                btnTest.SetBounds(r - Theme.S(88), Theme.S(84), Theme.S(88), Theme.S(30));
                btnExport.SetBounds(r - Theme.S(184), Theme.S(84), Theme.S(88), Theme.S(30));
                btnPub.SetBounds(r - Theme.S(280), Theme.S(84), Theme.S(88), Theme.S(30));
                btnGenKey.SetBounds(r - Theme.S(376), Theme.S(84), Theme.S(88), Theme.S(30));
                btnBrowseKey.SetBounds(r - Theme.S(410), Theme.S(85), Theme.S(28), Theme.S(26));
                txtKey.SetBounds(Theme.S(80), Theme.S(86), Math.Max(Theme.S(60), r - Theme.S(414) - Theme.S(80)), txtKey.Height);
                txtUser.SetBounds(Theme.S(390), Theme.S(52), Math.Max(Theme.S(120), r - Theme.S(390)), txtUser.Height);

                int half = (w - pad) / 2;
                int y2 = Theme.S(128) + pad;
                cardNic.SetBounds(0, y2, half, Theme.S(176));
                cardLan.SetBounds(half + pad, y2, w - half - pad, Theme.S(176));
                Reflow(cardNic);
                Reflow(cardLan);
                LayoutNicCard(cardNic, half, btnRefreshNics, cmbNic, btnDhcp, lblLanInfo);
                LayoutNicCard(cardLan, w - half - pad, btnDetectLan, cmbLan, null, lblLanInfo);
                int lanW = w - half - pad;
                lblLanInfo.Width = Math.Max(Theme.S(60), lanW - Theme.S(36));
                lblLanHint.Width = Math.Max(Theme.S(60), lanW - Theme.S(36));
                cardTun.SetBounds(0, y2 + Theme.S(176) + pad, w, Theme.S(124));
                Reflow(cardTun);
                btnManageTun.SetBounds(w - Theme.S(18) - Theme.S(120), Theme.S(46), Theme.S(120), Theme.S(30));
                lblTunInfo.SetBounds(Theme.S(18), Theme.S(84), Math.Max(Theme.S(60), w - Theme.S(36)), Theme.S(26));
            }
            else if (index == 1)
            {
                int rulesH = Math.Max(Theme.S(200), h - Theme.S(Pad + 86 + Pad + 190));
                cardRules.SetBounds(0, 0, w, rulesH);
                Reflow(cardRules);
                grid.SetBounds(Theme.S(18), Theme.S(50), Math.Max(Theme.S(60), w - Theme.S(36)), Math.Max(Theme.S(60), rulesH - Theme.S(50) - Theme.S(46)));
                btnAddRow.SetBounds(Theme.S(18), rulesH - Theme.S(40), Theme.S(88), Theme.S(30));
                btnDelRow.SetBounds(Theme.S(114), rulesH - Theme.S(40), Theme.S(88), Theme.S(30));
                lblRulesHint.SetBounds(Theme.S(212), rulesH - Theme.S(38), Math.Max(Theme.S(60), w - Theme.S(230)), Theme.S(26));
                int y = rulesH + pad;
                cardProc.SetBounds(0, y, w, Theme.S(86));
                Reflow(cardProc);
                btnAnalyze.SetBounds(w - Theme.S(18) - Theme.S(120), Theme.S(48), Theme.S(120), Theme.S(30));
                lblProcHint.Width = Math.Max(Theme.S(60), w - Theme.S(36) - Theme.S(136));
                y += Theme.S(86) + pad;
                cardAdv.SetBounds(0, y, w, Theme.S(190));
                Reflow(cardAdv);
                int r = w - Theme.S(18);
                btnBrowseLaunch.SetBounds(r - Theme.S(28), Theme.S(145), Theme.S(28), Theme.S(26));
                txtLaunchPath.SetBounds(Theme.S(90), Theme.S(146), Math.Max(Theme.S(60), r - Theme.S(36) - Theme.S(90)), txtLaunchPath.Height);
                txtIsolateExcept.SetBounds(Theme.S(90), Theme.S(114), Math.Max(Theme.S(100), Math.Min(Theme.S(240), r - Theme.S(90) - Theme.S(200))), txtIsolateExcept.Height);
                lblExceptHint.SetBounds(txtIsolateExcept.Right + Theme.S(8), Theme.S(112), Math.Max(Theme.S(60), r - txtIsolateExcept.Right - Theme.S(8)), Theme.S(26));
            }
            else
            {
                cardRun.SetBounds(0, 0, w, Theme.S(160));
                Reflow(cardRun);
                ring.SetBounds(Theme.S(18), Theme.S(48), Theme.S(104), Theme.S(104));
                lblStatus.SetBounds(Theme.S(134), Theme.S(50), Math.Max(Theme.S(60), w - Theme.S(152)), Theme.S(30));
                lblRunHint.SetBounds(Theme.S(134), Theme.S(130), Math.Max(Theme.S(60), w - Theme.S(152)), Theme.S(22));
                int y = Theme.S(160) + pad;
                cardTraffic.SetBounds(0, y, w, Theme.S(146));
                Reflow(cardTraffic);
                lblConn.SetBounds(Theme.S(18), Theme.S(46), Theme.S(240), Theme.S(28));
                lblRate.SetBounds(Theme.S(268), Theme.S(46), Math.Max(Theme.S(60), w - Theme.S(286)), Theme.S(28));
                spark.SetBounds(Theme.S(18), Theme.S(80), Math.Max(Theme.S(60), w - Theme.S(36)), Theme.S(54));
                y += Theme.S(146) + pad;
                cardLog.SetBounds(0, y, w, Math.Max(Theme.S(100), h - y));
                Reflow(cardLog);
                txtLog.SetBounds(Theme.S(18), Theme.S(50), Math.Max(Theme.S(60), w - Theme.S(36)), Math.Max(Theme.S(40), cardLog.Height - Theme.S(68)));
            }
        }

        // 半宽的网卡卡片：右上的按钮靠右，下拉框占掉剩下的宽度；第三行有按钮时也靠右
        private void LayoutNicCard(Card card, int w, Button topRight, ComboBox combo, Button thirdRow, Label info)
        {
            topRight.SetBounds(w - Theme.S(18) - topRight.Width, Theme.S(50), topRight.Width, topRight.Height);
            combo.SetBounds(Theme.S(58), Theme.S(52), Math.Max(Theme.S(60), topRight.Left - Theme.S(8) - combo.Left), combo.Height);
            if (thirdRow != null) thirdRow.SetBounds(w - Theme.S(18) - thirdRow.Width, Theme.S(118), thirdRow.Width, thirdRow.Height);
        }

        private NotifyIcon MakeTray()
        {
            NotifyIcon t = new NotifyIcon();
            t.Icon = AppIcon.Small;
            t.Text = "鹊桥 A";
            t.Visible = true;
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Font = Theme.Font(9f);
            menu.Items.Add("显示窗口", null, delegate { ShowMe(); });
            menu.Items.Add("启动鹊桥", null, delegate { ShowMe(); StartTunnel(); });
            menu.Items.Add("停止", null, delegate { StopTunnel(); });
            menu.Items.Add("切换角色…", null, delegate { SwitchRole(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitApp(); });
            t.ContextMenuStrip = menu;
            t.DoubleClick += delegate { ShowMe(); };
            return t;
        }

        // ---------- 耗时操作：一律放后台线程 ----------

        private static readonly Button[] NoButtons = new Button[0];

        // 期间禁用 disable 里的按钮；action 在后台线程跑，after 回到界面线程执行（无论是成功还是失败）
        private void RunInBackground(string what, Button[] disable, Action action, Action after)
        {
            Button[] buttons = disable ?? NoButtons;
            foreach (Button b in buttons) b.Enabled = false;
            Interlocked.Increment(ref busyOps);
            Log(what + "…");
            Thread t = new Thread(delegate()
            {
                Exception error = null;
                try { action(); }
                catch (Exception ex) { error = ex; }
                Ui(delegate
                {
                    foreach (Button b in buttons) b.Enabled = true;
                    Interlocked.Decrement(ref busyOps);
                    if (error != null)
                    {
                        Log(what + "失败: " + error.Message);
                        Msg.Warn(what + "失败：" + error.Message, Caption);
                    }
                    if (after != null) after();
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        // ---------- 网卡 ----------

        private bool fillingNics;

        private void NicChanged(object s, EventArgs e)
        {
            if (fillingNics) return;
            NicItem it = cmbNic.SelectedItem as NicItem;
            if (it == null) return;
            AppCfg.NicAlias = it.Alias;
            nicAutoPicked = false;      // 网卡下拉框一被用户动过，就不再把选择当成"随手选的第一项"
            ReportSave(AppCfg.Save());
        }

        private void RefreshNics()
        {
            string keep = cmbNic.SelectedItem == null ? AppCfg.NicAlias : ((NicItem)cmbNic.SelectedItem).Alias;
            fillingNics = true;
            cmbNic.Items.Clear();
            nicAutoPicked = false;
            try
            {
                int pick = -1, usb = -1;
                List<NicItem> all = Nics.All();
                for (int i = 0; i < all.Count; i++)
                {
                    NicItem it = all[i];
                    if (it.Alias.StartsWith("QueqiaoTun", StringComparison.OrdinalIgnoreCase)) continue;
                    cmbNic.Items.Add(it);
                    if (keep.Length > 0 && it.Alias == keep) pick = cmbNic.Items.Count - 1;
                    if (usb < 0 && it.LooksUsb) usb = cmbNic.Items.Count - 1;
                }
                if (pick < 0 && usb >= 0) pick = usb;
                if (pick < 0 && cmbNic.Items.Count > 0) { pick = 0; nicAutoPicked = true; }
                if (pick >= 0) cmbNic.SelectedIndex = pick;
                if (cmbNic.Items.Count == 0) Log("没有找到任何网卡。请确认连接 B 的 USB 网卡已经插好。");
                else if (pick == usb && keep.Length == 0) Log("已自动选中 USB 网卡，请确认它就是连接 B 的那块。");
                else if (nicAutoPicked) Log("没有自动找到 USB 网卡，暂选了列表里的第一块。启动隧道前请在「连接配置」里选中连接 B 的那块网卡。");
            }
            catch (Exception ex) { Log("枚举网卡失败: " + ex.Message); }
            finally { fillingNics = false; }
        }

        private void OnBrowseKey()
        {
            SaveFileDialog d = new SaveFileDialog();
            d.Filter = "私钥文件|*.*";
            d.FileName = txtKey.Text;
            if (d.ShowDialog(this) == DialogResult.OK) txtKey.Text = d.FileName;
        }

        // 把选中的网卡设成私有链路地址。netsh 最长要等 20 秒，放后台
        private void OnApplyNicIp()
        {
            NicItem it = cmbNic.SelectedItem as NicItem;
            if (it == null) { Msg.Warn("请先选择私有网卡。", Caption); return; }
            string ip, alias = it.Alias;
            int prefix;
            try { ip = RuleTable.ValidateLinkIp(txtLocalIp.Text, out prefix, txtPrefix.Text, "IP "); }
            catch (Exception ex) { Msg.Warn(ex.Message, Caption); return; }
            // 这块网卡上已有别处来的地址：改地址多半会断网，先让用户确认
            string foreign = ForeignAddresses(it, ip, prefix);
            if (foreign.Length > 0 && !Msg.Confirm(
                "网卡 " + alias + " 上已有其它网段的地址：" + foreign + "\r\n改成 " + ip + "/" + prefix + " 后这些地址会被替换，现有网络可能中断。\r\n\r\n确定继续吗？", Caption)) return;
            RunInBackground("设置网卡 " + alias, new Button[] { btnApplyIp }, delegate
            {
                Cmd.Result r = Sh("netsh", string.Format("interface ipv4 set address name=\"{0}\" static {1} {2}", alias, ip, Net.PrefixToMask(prefix)), 20000);
                if (!r.Ok) throw new Exception(r.Output + "\r\n请检查网卡名和权限。");
                Log("设置网卡 " + alias + " -> " + ip + "/" + prefix);
                AppCfg.NicAlias = alias; AppCfg.LocalIp = ip; AppCfg.Prefix = prefix;
            }, delegate
            {
                txtLocalIp.Text = ip;
                nicAutoPicked = false;
                ReportSave(AppCfg.Save());
                Msg.Info("已设置。", Caption);
            });
        }

        // 网卡上不属于私有链路网段的地址（link-local 的 169.254.x.x 没有记录，不算），有则返回它们的文字
        private static string ForeignAddresses(NicItem it, string ip, int prefix)
        {
            uint net, addr;
            int p;
            if (!Net.TryParseCidr(ip + "/" + prefix, out net, out p)) return "";
            StringBuilder sb = new StringBuilder();
            foreach (string s in it.IPv4)
            {
                if (Net.TryToUint(s, out addr) && Net.InSubnet(addr, net, p)) continue;
                if (sb.Length > 0) sb.Append("、");
                sb.Append(s);
            }
            return sb.ToString();
        }

        // 地址落在私有链路网段里的网卡就是隧道网卡本身
        private static bool IsTunnelNic(NicItem it)
        {
            uint net, addr;
            int p;
            if (!Net.TryParseCidr(AppCfg.LocalIp + "/" + AppCfg.Prefix, out net, out p)) return false;
            foreach (string s in it.IPv4)
                if (Net.TryToUint(s, out addr) && Net.InSubnet(addr, net, p)) return true;
            return false;
        }

        // 把网卡恢复成自动获取地址（IP 和 DNS）。这是「应用 IP」的撤销操作
        private void OnApplyDhcp(ComboBox combo, string what)
        {
            NicItem it = combo.SelectedItem as NicItem;
            if (it == null) { Msg.Warn("请先选择" + what + "。", Caption); return; }
            string alias = it.Alias;
            if (!Msg.Confirm("将把网卡 " + alias + " 恢复为自动获取（IP 和 DNS 都改回 DHCP）。\r\n\r\n确定继续吗？", Caption)) return;
            RunInBackground("恢复自动获取 " + alias, new Button[] { btnDhcp }, delegate
            {
                Cmd.Result a = Sh("netsh", string.Format("interface ipv4 set address name=\"{0}\" dhcp", alias), 20000);
                Cmd.Result d = Sh("netsh", string.Format("interface ipv4 set dnsservers name=\"{0}\" dhcp", alias), 20000);
                if (!a.Ok) throw new Exception(a.Output);
                Log("网卡 " + alias + " 已恢复为自动获取。" + (d.Ok ? "" : " DNS 未能改回自动：" + d.Output));
            }, delegate { RefreshNics(); RefreshLan(false); Msg.Info("已恢复为自动获取。", Caption); });
        }

        // 内网网卡：外网隔离按它来限定范围。自动识别优先挑"有默认网关的有线网卡"，且不是隧道网卡和虚拟网卡
        private void RefreshLan(bool autoSelect)
        {
            string keep = autoSelect ? "" : (cmbLan.SelectedItem == null ? AppCfg.LanAlias : ((NicItem)cmbLan.SelectedItem).Alias);
            fillingNics = true;
            cmbLan.Items.Clear();
            try
            {
                NicItem best = null;
                int bestScore = -1;
                foreach (NicItem it in Nics.All())
                {
                    if (!it.Up || it.LooksVirtual || IsTunnelNic(it)) continue;
                    if (it.IPv4.Count == 0 && it.IPv6Global.Count == 0) continue;
                    cmbLan.Items.Add(it);
                    int score = (it.Gateways.Count > 0 ? 4 : 0) + (it.Wired ? 2 : 0) + (it.Alias == AppCfg.LanAlias ? 10 : 0);
                    if (score > bestScore) { bestScore = score; best = it; }
                }
                if (autoSelect && best != null) { AppCfg.LanAlias = best.Alias; keep = best.Alias; }
                for (int i = 0; i < cmbLan.Items.Count; i++)
                    if (((NicItem)cmbLan.Items[i]).Alias == keep) { cmbLan.SelectedIndex = i; break; }
                if (autoSelect && best != null) Log("内网网卡识别为 " + best.Alias + "。不对的话请在「连接配置」里手动选择。");
            }
            catch (Exception ex) { Log("识别内网网卡失败: " + ex.Message); }
            finally { fillingNics = false; }
            UpdateLanInfo();
        }

        private void LanChanged(object s, EventArgs e)
        {
            if (fillingNics) return;
            NicItem it = cmbLan.SelectedItem as NicItem;
            if (it == null) return;
            AppCfg.LanAlias = it.Alias;
            ReportSave(AppCfg.Save());
            UpdateLanInfo();
        }

        private void UpdateLanInfo()
        {
            NicItem it = cmbLan.SelectedItem as NicItem;
            if (it == null) { lblLanInfo.Text = "IP：未选择（识别不到时外网隔离不会启用）"; return; }
            string s = it.IPv4.Count > 0 ? string.Join(", ", it.IPv4.ToArray()) : "无 IPv4 地址";
            if (it.Gateways.Count > 0) s += "   网关 " + string.Join(", ", it.Gateways.ToArray());
            if (it.Dns.Count > 0) s += "   DNS " + string.Join(", ", it.Dns.ToArray());
            lblLanInfo.Text = "IP：" + s;
        }

        // ---------- 密钥 ----------

        // 只认系统自带的 OpenSSH 客户端目录，不从 PATH 里找：管理员进程不该从路径上加载可执行文件
        private static string FindTool(string exe)
        {
            string sys = Path.Combine(Environment.SystemDirectory, "OpenSSH\\" + exe);
            return File.Exists(sys) ? sys : null;
        }

        private static string NeedTool(string exe)
        {
            string path = FindTool(exe);
            if (path == null)
                throw new Exception("找不到 " + exe + "：请确认本机已安装 OpenSSH 客户端（Win10 1809 及以上自带）。");
            return path;
        }

        private void OnGenKey() { GenKeyAsync(false); }

        // 生成密钥（ssh-keygen 最长 20 秒，放后台）。startAfter = true 时生成完直接启动隧道
        private void GenKeyAsync(bool startAfter)
        {
            string key;
            try
            {
                key = txtKey.Text.Trim();
                RuleTable.ValidateKeyPath(key);
                // 只写了文件名时保存到程序目录
                if (Path.GetDirectoryName(key) == "")
                {
                    key = Path.Combine(AppCfg.BaseDir, key);
                    txtKey.Text = key;
                }
                if (File.Exists(key) && !Msg.Confirm("密钥已存在，是否重新生成？旧的公钥将失效，B 端需要重新保存新的公钥。", Caption)) return;
            }
            catch (Exception ex) { Msg.Warn("生成密钥失败：" + ex.Message, Caption); return; }
            string path = key;
            RunInBackground("生成密钥", new Button[] { btnGenKey, btnTest }, delegate
            {
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch { }
                    try { File.Delete(path + ".pub"); } catch { }
                }
                Cmd.Result r = Cmd.Run(NeedTool("ssh-keygen.exe"), string.Format("-t ed25519 -f \"{0}\" -N \"\" -q", path), 20000, Cmd.Utf8);
                if (!File.Exists(path + ".pub"))
                    throw new Exception("请确认本机已安装 OpenSSH 客户端（Win10 1809 及以上自带）。\r\n" + r.Output);
                // OpenSSH 要求私钥只有本用户/SYSTEM/管理员可读，放在权限较宽的目录里会被直接拒绝使用
                Cmd.Result acl = Qq.TightenKeyAcl(path, true);
                keyAclFixed = acl.Ok;
                Log("已生成密钥: " + path + (acl.Ok ? "" : "（收紧权限失败: " + acl.Output + "）"));
                AppCfg.KeyPath = path;
            }, delegate
            {
                ReportSave(AppCfg.Save());
                if (startAfter) StartTunnel();
                else OnShowPub();
            });
        }

        private void OnShowPub()
        {
            try
            {
                string pub = txtKey.Text.Trim() + ".pub";
                if (!File.Exists(pub)) { Msg.Warn("还没有公钥，请先生成密钥。", Caption); return; }
                string text = File.ReadAllText(pub).Trim();
                Form f = new DpiForm();
                f.Text = "公钥 - 复制后粘贴到 B 端程序";
                f.ClientSize = new Size(Theme.S(720), Theme.S(180));
                f.StartPosition = FormStartPosition.CenterParent;
                f.MinimizeBox = false;
                f.MaximizeBox = false;
                f.BackColor = Theme.Bg;
                TextBox tb = new TextBox();
                tb.Multiline = true;
                tb.ReadOnly = true;
                tb.BorderStyle = BorderStyle.FixedSingle;
                tb.BackColor = Theme.InputBg;
                tb.Text = text;
                tb.Dock = DockStyle.Fill;
                tb.Font = Theme.Mono(9f);
                FlowLayoutPanel buttons = new FlowLayoutPanel();
                buttons.Dock = DockStyle.Bottom;
                buttons.Height = Theme.S(46);
                buttons.FlowDirection = FlowDirection.LeftToRight;
                buttons.Padding = new Padding(Theme.S(8), Theme.S(6), 0, 0);
                buttons.WrapContents = false;
                FlatButton copy = new FlatButton(); copy.Text = "复制到剪贴板"; copy.Primary = true; copy.Size = new Size(Theme.S(130), Theme.S(32));
                copy.Font = Theme.Font(9f, FontStyle.Bold);
                copy.Click += delegate(object s, EventArgs e) { Clipboard.SetText(text); Msg.Info("已复制。", Caption); };
                FlatButton save = new FlatButton(); save.Text = "保存为文件"; save.Size = new Size(Theme.S(110), Theme.S(32)); save.Font = Theme.Font(9f);
                save.Click += delegate(object s, EventArgs e) { if (ExportPubFile()) Msg.Info("已保存。", Caption); };
                buttons.Controls.Add(copy);
                buttons.Controls.Add(save);
                f.Controls.Add(tb);
                f.Controls.Add(buttons);
                f.ShowDialog(this);
            }
            catch (Exception ex) { Log("读取公钥失败: " + ex.Message); }
        }

        // 公钥另存一份到程序目录的 queqiao-a.pub：拿 U 盘拷到 B 机，用「从文件导入公钥」即可，不用手抄
        private bool ExportPubFile()
        {
            string pub = txtKey.Text.Trim() + ".pub";
            if (!File.Exists(pub)) { Msg.Warn("还没有公钥，请先生成密钥。", Caption); return false; }
            string target = Path.Combine(AppCfg.BaseDir, "queqiao-a.pub");
            File.Copy(pub, target, true);
            Log("公钥已导出到 " + target);
            return true;
        }

        private void OnExportPub()
        {
            try
            {
                if (ExportPubFile())
                    Msg.Info("公钥已保存到程序目录的 queqiao-a.pub。\r\n\r\n把它拷到 B 机（比如用 U 盘），在 B 端点「从文件导入公钥」即可。", Caption);
            }
            catch (Exception ex) { Log("导出公钥失败: " + ex.Message); Msg.Warn("导出公钥失败：" + ex.Message, Caption); }
        }

        private int ReadPort()
        {
            int port;
            int.TryParse(txtPort.Text.Trim(), out port);
            return port;
        }

        private void OnTestSsh()
        {
            string key, server, user;
            int port;
            try
            {
                key = txtKey.Text.Trim();
                RuleTable.ValidateKeyPath(key);
                server = txtServer.Text.Trim();
                user = txtUser.Text.Trim();
                port = ReadPort();
                RuleTable.ValidateEndpoint(server, port, user);
                if (!File.Exists(key)) { Msg.Warn("找不到私钥，请先生成。", Caption); return; }
            }
            catch (Exception ex) { Msg.Warn("测试连接失败：" + ex.Message, Caption); return; }
            RunInBackground("测试连接", new Button[] { btnTest }, delegate
            {
                string args = string.Format("-o BatchMode=yes -o ConnectTimeout=6 -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=\"{0}\" -i \"{1}\" -p {2} \"{3}@{4}\" \"whoami\"",
                    AppCfg.KnownHostsPath, key, port, user, server);
                Cmd.Result r = Cmd.Run(NeedTool("ssh.exe"), args, 15000, Cmd.Utf8);
                Log("测试连接: " + r.Output);
                string result = r.Output;
                bool ok = r.Ok;
                Ui(delegate { if (ok) Msg.Info("连接成功，B 机返回：" + result, Caption); else Msg.Warn("连接失败：\r\n" + result, Caption); });
            }, null);
        }

        // B 重装/更换后主机指纹变化，ssh 会一直拒绝连接；这里删掉本机记录的旧指纹（两次 ssh-keygen 各最长 15 秒，放后台）
        private void OnResetHostKey()
        {
            string server = txtServer.Text.Trim();
            int port = ReadPort();
            try { RuleTable.ValidateServerPort(server, port); }
            catch (Exception ex) { Msg.Warn(ex.Message, Caption); return; }
            string kh = AppCfg.KnownHostsPath;
            if (!File.Exists(kh))
            {
                Msg.Info("本机还没有记录过 B 机的主机指纹，无需重置。", Caption);
                return;
            }
            if (!Msg.Confirm(
                "将删除本机记录的 B 机（" + server + "）主机指纹，下一次连接会重新信任它当前的指纹。\r\n"
                + "只在你确认 B 机重装或更换过时使用。\r\n\r\n确定重置吗？", Caption)) return;
            RunInBackground("重置主机指纹", new Button[] { btnResetKey }, delegate
            {
                string kg = NeedTool("ssh-keygen.exe");
                // 默认端口的记录不带端口后缀，非默认端口是 [地址]:端口
                Cmd.Result a = Cmd.Run(kg, "-R \"" + server + "\" -f \"" + kh + "\"", 15000, Cmd.Utf8);
                Cmd.Result b = port == 22 ? a : Cmd.Run(kg, "-R \"[" + server + "]:" + port + "\" -f \"" + kh + "\"", 15000, Cmd.Utf8);
                Log("已重置主机指纹。\r\n" + a.Output + (port == 22 ? "" : "\r\n" + b.Output));
            }, delegate
            {
                hostKeyMismatch = false;
                UpdateStatus("主机指纹已重置，可以重新启动鹊桥", Color.DarkOrange);
            });
        }

        // ---------- 启动程序（K5：不再写死某个 AI 客户端） ----------

        private void OnBrowseLaunch()
        {
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = "程序|*.exe|所有文件|*.*";
            d.FileName = txtLaunchPath.Text;
            if (d.ShowDialog(this) == DialogResult.OK)
            {
                txtLaunchPath.Text = d.FileName;
                AppCfg.LaunchPath = d.FileName;
                ReportSave(AppCfg.Save());
                UpdateLaunchButton();
            }
        }

        // 按钮文字跟随配置的程序：没有配置时提示用户去选
        private void UpdateLaunchButton()
        {
            string name = AppCfg.LaunchName;
            if (name.Length == 0 && AppCfg.LaunchPath.Length > 0)
            {
                try { name = Path.GetFileNameWithoutExtension(AppCfg.LaunchPath); } catch { }
            }
            btnLaunch.Text = name.Length > 0 ? "启动 " + name : "启动程序…";
        }

        private void OnLaunch()
        {
            string p = txtLaunchPath.Text.Trim();
            if (p.Length == 0)
            {
                OnBrowseLaunch();
                if (txtLaunchPath.Text.Trim().Length == 0) return;
                p = txtLaunchPath.Text.Trim();
            }
            if (!File.Exists(p)) { Msg.Warn("找不到程序: " + p + "\r\n请点右侧「…」重新选择。", Caption); return; }
            AppCfg.LaunchPath = p;
            ReportSave(AppCfg.Save());
            UpdateLaunchButton();
            if (tunnelOn) { LaunchNow(); return; }
            if (!Msg.Confirm("鹊桥隧道还没运行，此时启动的程序连不上隧道里的服务。\r\n是否先启动鹊桥，隧道就绪后再打开它？", Caption)) return;
            launchAfterStart = true;
            StartTunnel();
        }

        private void LaunchNow()
        {
            try
            {
                string p = AppCfg.LaunchPath;
                if (!File.Exists(p)) { Msg.Warn("找不到程序: " + p, Caption); return; }
                Process.Start(p);
                Log("已启动程序: " + p);
            }
            catch (Exception ex) { Log("启动程序失败: " + ex.Message); }
        }
    }
}
