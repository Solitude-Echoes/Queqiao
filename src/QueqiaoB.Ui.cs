using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Queqiao;

namespace QueqiaoB
{
    // B 端主窗口的界面部分：三个页面（链路与服务 / A 端公钥 / 状态与日志）
    internal partial class MainForm
    {
        private const int Pad = 16;

        private ComboBox cmbNic;
        private TextBox txtIp, txtPrefix, txtPort, txtKeys, txtLog;
        private Label lblSvc, lblListen, lblPath, lblLinkInfo, lblSvcState, lblSessions, lblConnHint, lblHintA, lblHintLink, lblHintKeys;
        private Button btnInstall, btnCfg, btnFw, btnStartSvc, btnStopSvc, btnRestore, btnRefreshStatus, btnRefreshNics, btnApplyIp, btnDhcp, btnSaveKeys, btnImportKeys, btnReloadKeys, btnClearKeys;
        private ActivityRing ring;
        private Sparkline spark;
        private NotifyIcon tray;
        private Card cardLink, cardSvc, cardInfo, cardKeys, cardConn, cardLog;

        public MainForm()
            : base("QUEQIAO  ·  B 机 出口机", "v" + AppInfo.Version, new Size(720, 520), new Size(960, 540))
        {
            BuildPageLink();
            BuildPageKeys();
            BuildPageMonitor();
            tray = MakeTray();
            cmbNic.SelectedIndexChanged += NicChanged;
            txtIp.TextChanged += delegate(object s, EventArgs e) { UpdateLinkInfo(); };
            txtPort.TextChanged += delegate(object s, EventArgs e) { UpdateLinkInfo(); };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (busy) { e.Cancel = true; Msg.Warn("有操作正在进行，请等它结束再关闭。", Caption); return; }
                tmrStatus.Stop();
                tray.Visible = false;
            };
            FinishShell();

            log = new AppLog(txtLog, Path.Combine(AppInfo.Dir, "queqiao-b.log"));
            BCfg.Load();
            LoadCfgToUi();
            RefreshNics();
            LoadKeys();
            RefreshStatus();
            Log("鹊桥 B 已启动。默认的私有链路地址是 10.10.10.1/24、SSH 端口 22（点「应用 IP」和「重新应用配置」生效），SSH 服务只在这个地址上监听。");
            foreach (string w in BCfg.Warnings) Log("注意：" + w);
            if (!Net.IsAdmin()) Log("警告：当前不是管理员权限，安装服务/防火墙可能失败。");
            tmrStatus.Start();
        }

        // ---------- 页面搭建 ----------

        private void BuildPageLink()
        {
            Panel page = NewPage("链路与服务");

            cardLink = new Card(); cardLink.Title = "私有链路网卡（用网线连接 A 的那块网卡）"; page.Controls.Add(cardLink);
            MakeLabel(cardLink, "网卡", 18, 50, 36);
            cmbNic = MakeCombo(cardLink, 58, 52, 300);
            btnRefreshNics = MakeButton(cardLink, "刷新", 0, 50, 92, 28, false, delegate { RefreshNics(); });
            MakeLabel(cardLink, "IP", 18, 84, 24);
            txtIp = MakeText(cardLink, 46, 86, 110);
            MakeLabel(cardLink, "前缀", 164, 84, 36);
            txtPrefix = MakeText(cardLink, 204, 86, 40);
            MakeLabel(cardLink, "SSH 端口", 252, 84, 62);
            txtPort = MakeText(cardLink, 318, 86, 60);
            btnDhcp = MakeButton(cardLink, "恢复自动获取", 480, 84, 110, 28, false, delegate { OnApplyDhcp(); });
            btnApplyIp = MakeButton(cardLink, "应用 IP", 384, 84, 88, 28, true, delegate { OnApplyNicIp(); });
            lblHintLink = MakeLabel(cardLink, "默认 10.10.10.1/24、端口 22。改了地址或端口后，点「重新应用配置」并「启动服务」。", 18, 120, 400);

            cardSvc = new Card(); cardSvc.Title = "SSH 服务（自动安装、配置、防火墙）"; page.Controls.Add(cardSvc);
            lblSvc = MakeLabel(cardSvc, "服务：-", 18, 50, 300, Theme.Text);
            lblListen = MakeLabel(cardSvc, "监听：-", 326, 50, 200, Theme.Sub);
            lblPath = MakeLabel(cardSvc, "程序：-", 18, 78, 400, Theme.Sub);
            btnInstall = MakeButton(cardSvc, "安装 / 修复 OpenSSH", 18, 108, 160, 34, true, delegate { OnInstall(); });
            btnCfg = MakeButton(cardSvc, "重新应用配置", 186, 108, 120, 34, false, delegate { ApplyAll(); });
            btnFw = MakeButton(cardSvc, "更新防火墙", 314, 108, 100, 34, false, delegate { RunInBackground("更新防火墙", delegate { Report(ApplyFirewall()); }); });
            btnStartSvc = MakeButton(cardSvc, "启动服务", 422, 108, 90, 34, false, delegate { RunInBackground("启动 SSH 服务", delegate { Report(EnsureService(false)); }); });
            btnStopSvc = MakeButton(cardSvc, "停止服务", 520, 108, 90, 34, false, delegate { RunInBackground("停止 SSH 服务", delegate { Report(StopService()); }); });
            btnRefreshStatus = MakeButton(cardSvc, "刷新状态", 618, 108, 84, 34, false, delegate { RefreshStatus(); });
            btnRestore = MakeButton(cardSvc, "还原配置", 18, 152, 120, 34, false, delegate { OnRestore(); });
            ((FlatButton)btnRestore).Danger = true;
            lblHintA = MakeLabel(cardSvc,
                "顺序：应用 IP → 安装 / 修复 OpenSSH → 保存 A 的公钥 → 启动服务。服务只监听私有链路地址，防火墙只放行该网段。\r\n"
                + "A 端「用户」应填写本机的管理员账户：" + AccountHint, 150, 150, 400);

            cardInfo = new Card(); cardInfo.Title = "连接信息"; page.Controls.Add(cardInfo);
            lblLinkInfo = MakeLabel(cardInfo, "", 18, 50, 400, Theme.Text);
        }

        private void BuildPageKeys()
        {
            Panel page = NewPage("A 端公钥");

            cardKeys = new Card(); cardKeys.Title = "A 端公钥（在 A 端点「查看公钥」复制粘贴；或 A 端「导出公钥」后用 U 盘拷过来，再点「从文件导入公钥」）"; page.Controls.Add(cardKeys);
            txtKeys = new TextBox();
            txtKeys.Multiline = true;
            txtKeys.ScrollBars = ScrollBars.Vertical;
            txtKeys.BorderStyle = BorderStyle.FixedSingle;
            txtKeys.BackColor = Theme.InputBg;
            cardKeys.Controls.Add(txtKeys);
            btnSaveKeys = MakeButton(cardKeys, "保存公钥", 18, 0, 110, 32, true, delegate { SaveKeys(); });
            btnImportKeys = MakeButton(cardKeys, "从文件导入公钥", 136, 0, 140, 32, false, delegate { OnImportKeys(); });
            btnReloadKeys = MakeButton(cardKeys, "重新读取", 284, 0, 100, 32, false, delegate { LoadKeys(); });
            btnClearKeys = MakeButton(cardKeys, "清空", 392, 0, 80, 32, false, delegate { txtKeys.Text = ""; });
            lblHintKeys = MakeLabel(cardKeys, "每行一个公钥；保存时自动收紧文件权限，立即生效，无需重启服务。", 484, 0, 200);
        }

        private void BuildPageMonitor()
        {
            Panel page = NewPage("状态与日志");

            cardConn = new Card(); cardConn.Title = "连接状态"; page.Controls.Add(cardConn);
            ring = new ActivityRing();
            cardConn.Controls.Add(ring);
            lblSvcState = MakeLabel(cardConn, "SSH 服务：-", 128, 48, 300, Theme.Text);
            lblSessions = MakeLabel(cardConn, "SSH 会话  —", 128, 80, 300, Theme.Text);
            lblConnHint = MakeLabel(cardConn, "监听 -", 128, 108, 300);
            spark = new Sparkline();
            cardConn.Controls.Add(spark);

            cardLog = new Card(); cardLog.Title = "日志（同时写入程序目录的 queqiao-b.log）"; page.Controls.Add(cardLog);
            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.ReadOnly = true;
            txtLog.BackColor = Theme.InputBg;
            txtLog.ForeColor = Theme.Text;
            txtLog.BorderStyle = BorderStyle.FixedSingle;
            cardLog.Controls.Add(txtLog);

            // 每秒刷新会话数和折线；服务与监听状态每 5 秒重新查一次
            tmrStatus = new System.Windows.Forms.Timer();
            tmrStatus.Interval = 1000;
            tmrStatus.Tick += delegate(object s, EventArgs e) { StatusTick(); };
        }

        protected override void OnFontsApplied()
        {
            if (txtLog == null) return;
            txtLog.Font = Theme.Mono(9f);
            txtKeys.Font = Theme.Mono(9f);
            lblSvcState.Font = Theme.Font(12f, FontStyle.Bold);
            lblSessions.Font = Theme.Font(10.5f);
            foreach (Card c in new Card[] { cardLink, cardSvc, cardInfo, cardKeys, cardConn, cardLog }) c.ApplyFont();
            if (tray != null && tray.ContextMenuStrip != null) tray.ContextMenuStrip.Font = Theme.Font(9f);
        }

        protected override void LayoutPage(int index, int w, int h)
        {
            int pad = Theme.S(Pad);
            if (index == 0)
            {
                cardLink.SetBounds(0, 0, w, Theme.S(150));
                Reflow(cardLink);
                btnRefreshNics.SetBounds(w - Theme.S(18) - Theme.S(92), Theme.S(50), Theme.S(92), Theme.S(28));
                cmbNic.SetBounds(Theme.S(58), Theme.S(52), Math.Max(Theme.S(60), btnRefreshNics.Left - Theme.S(8) - cmbNic.Left), cmbNic.Height);
                lblHintLink.Width = Math.Max(Theme.S(60), w - Theme.S(36));
                cardSvc.SetBounds(0, Theme.S(150) + pad, w, Theme.S(200));
                Reflow(cardSvc);
                lblListen.Width = Math.Max(Theme.S(60), w - Theme.S(344));
                lblPath.Width = Math.Max(Theme.S(60), w - Theme.S(36));
                lblHintA.SetBounds(Theme.S(150), Theme.S(148), Math.Max(Theme.S(60), w - Theme.S(168)), Theme.S(48));
                cardInfo.SetBounds(0, Theme.S(150) + pad + Theme.S(200) + pad, w, Theme.S(120));
                Reflow(cardInfo);
                lblLinkInfo.SetBounds(Theme.S(18), Theme.S(50), Math.Max(Theme.S(60), w - Theme.S(36)), Theme.S(62));
            }
            else if (index == 1)
            {
                cardKeys.SetBounds(0, 0, w, h);
                Reflow(cardKeys);
                int by = h - Theme.S(44);
                txtKeys.SetBounds(Theme.S(18), Theme.S(50), Math.Max(Theme.S(60), w - Theme.S(36)), Math.Max(Theme.S(40), by - Theme.S(8) - Theme.S(50)));
                btnSaveKeys.SetBounds(Theme.S(18), by, Theme.S(110), Theme.S(32));
                btnImportKeys.SetBounds(Theme.S(136), by, Theme.S(140), Theme.S(32));
                btnReloadKeys.SetBounds(Theme.S(284), by, Theme.S(100), Theme.S(32));
                btnClearKeys.SetBounds(Theme.S(392), by, Theme.S(80), Theme.S(32));
                lblHintKeys.SetBounds(Theme.S(484), by, Math.Max(Theme.S(60), w - Theme.S(502)), Theme.S(32));
            }
            else
            {
                cardConn.SetBounds(0, 0, w, Theme.S(150));
                Reflow(cardConn);
                ring.SetBounds(Theme.S(18), Theme.S(46), Theme.S(96), Theme.S(96));
                int textW = Math.Max(Theme.S(60), w - Theme.S(128) - Theme.S(350));
                lblSvcState.SetBounds(Theme.S(128), Theme.S(48), textW, Theme.S(28));
                lblSessions.SetBounds(Theme.S(128), Theme.S(80), textW, Theme.S(26));
                lblConnHint.SetBounds(Theme.S(128), Theme.S(108), textW, Theme.S(24));
                spark.SetBounds(w - Theme.S(338), Theme.S(54), Theme.S(320), Theme.S(74));
                cardLog.SetBounds(0, Theme.S(150) + pad, w, Math.Max(Theme.S(100), h - Theme.S(150) - pad));
                Reflow(cardLog);
                txtLog.SetBounds(Theme.S(18), Theme.S(50), Math.Max(Theme.S(60), w - Theme.S(36)), Math.Max(Theme.S(40), cardLog.Height - Theme.S(68)));
            }
        }

        private NotifyIcon MakeTray()
        {
            NotifyIcon t = new NotifyIcon();
            t.Icon = AppIcon.Small;
            t.Text = "鹊桥 B";
            t.Visible = true;
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Font = Theme.Font(9f);
            menu.Items.Add("显示窗口", null, delegate { Show(); WindowState = FormWindowState.Normal; Activate(); });
            menu.Items.Add("切换角色…", null, delegate { SwitchRole(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitApp(); });
            t.ContextMenuStrip = menu;
            t.DoubleClick += delegate { Show(); WindowState = FormWindowState.Normal; Activate(); };
            return t;
        }
    }
}
