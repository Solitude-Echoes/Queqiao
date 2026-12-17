using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Queqiao
{
    // 角色选择窗口：同一个程序在 A 机上做操作机，在 B 机上做出口机
    internal class RoleForm : DpiForm
    {
        internal string Role = "";
        internal bool Remember;
        private Label lblLogo, lblSub, lblDesc, lblHint;
        private FlatButton btnA, btnB;
        private CheckBox chkRemember;

        internal RoleForm()
        {
            Text = "鹊桥 · 选择本机角色";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Icon = AppIcon.Large;

            lblLogo = new Label(); lblLogo.Text = "鹊桥"; lblLogo.ForeColor = Theme.Text; lblLogo.BackColor = Color.White; lblLogo.AutoSize = false; lblLogo.UseMnemonic = false;
            lblSub = new Label(); lblSub.Text = "QUEQIAO  ·  选择本机角色"; lblSub.ForeColor = Theme.Sub; lblSub.BackColor = Color.White; lblSub.AutoSize = false; lblSub.UseMnemonic = false;
            lblDesc = new Label();
            lblDesc.Text = "A 机：隔离内网里的操作机，运行 AI 等程序，由它建立并维持隧道。\r\nB 机：用网线与 A 机直连的外网出口机，提供 SSH 服务。";
            lblDesc.ForeColor = Theme.Sub; lblDesc.BackColor = Color.White; lblDesc.AutoSize = false; lblDesc.UseMnemonic = false;
            btnA = new FlatButton(); btnA.Text = "以 A 机运行（操作机）"; btnA.Primary = true;
            btnA.Click += delegate(object s, EventArgs e) { Role = "A"; DialogResult = DialogResult.OK; Close(); };
            btnB = new FlatButton(); btnB.Text = "以 B 机运行（出口机）";
            btnB.Click += delegate(object s, EventArgs e) { Role = "B"; DialogResult = DialogResult.OK; Close(); };
            chkRemember = new CheckBox(); chkRemember.Text = "以后默认用这个角色启动（可在托盘菜单里切换）"; chkRemember.AutoSize = false; chkRemember.BackColor = Color.White;
            lblHint = new Label();
            lblHint.Text = "第一次使用请先在 B 机上运行：应用 IP → 安装 / 修复 OpenSSH → 保存 A 机的公钥，\r\n然后再到 A 机上运行。";
            lblHint.ForeColor = Theme.Sub; lblHint.BackColor = Color.White; lblHint.AutoSize = false; lblHint.UseMnemonic = false;
            Controls.Add(lblLogo); Controls.Add(lblSub); Controls.Add(lblDesc); Controls.Add(btnA); Controls.Add(btnB); Controls.Add(chkRemember); Controls.Add(lblHint);
            AcceptButton = btnA;
            ApplyFonts();
            LayoutAll();
        }

        private void ApplyFonts()
        {
            lblLogo.Font = Theme.Font(24f, FontStyle.Bold);
            lblSub.Font = Theme.Font(9f);
            lblDesc.Font = Theme.Font(9f);
            btnA.Font = Theme.Font(11f, FontStyle.Bold);
            btnB.Font = Theme.Font(11f, FontStyle.Bold);
            chkRemember.Font = Theme.Font(9f);
            lblHint.Font = Theme.Font(8.5f);
        }

        // 界面按 96 DPI 设计（520 × 352）
        private void LayoutAll()
        {
            ClientSize = new Size(Theme.S(520), Theme.S(352));
            lblLogo.SetBounds(Theme.S(32), Theme.S(22), Theme.S(200), Theme.S(48));
            lblSub.SetBounds(Theme.S(34), Theme.S(70), Theme.S(440), Theme.S(22));
            lblDesc.SetBounds(Theme.S(34), Theme.S(98), Theme.S(460), Theme.S(44));
            btnA.SetBounds(Theme.S(32), Theme.S(148), Theme.S(456), Theme.S(52));
            btnB.SetBounds(Theme.S(32), Theme.S(210), Theme.S(456), Theme.S(52));
            chkRemember.SetBounds(Theme.S(32), Theme.S(274), Theme.S(456), Theme.S(24));
            lblHint.SetBounds(Theme.S(34), Theme.S(304), Theme.S(456), Theme.S(40));
        }

        protected override void OnDpiChanged(float oldDpi, float newDpi, Rectangle suggested)
        {
            base.OnDpiChanged(oldDpi, newDpi, suggested);
            ApplyFonts();
            LayoutAll();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            Remember = chkRemember.Checked;
            base.OnFormClosing(e);
        }
    }

    internal static class Program
    {
        // 退出后要带什么参数重新启动自己（「切换角色」用）；由 Main 在释放单实例互斥体之后执行
        internal static string RelaunchArgs;

        [STAThread]
        private static int Main(string[] args)
        {
            string role = null;
            bool ask = false;
            foreach (string raw in args)
            {
                string a = (raw ?? "").Trim().TrimStart('-', '/').ToLowerInvariant();
                if (a == "a") role = "A";
                else if (a == "b") role = "B";
                else if (a == "role") ask = true;
            }

            bool created;
            // Global\ 前缀：整机只允许一个实例（不限登录会话）。A、B 两个角色会争抢 hosts、同一个本地端口和 sshd_config
            using (Mutex m = NewMutex(out created))
            {
                if (!created)
                {
                    MessageBox.Show("鹊桥已经在运行，请查看任务栏托盘。", AppInfo.Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                Theme.SetFactor(Native.SystemDpi() / 96F);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                string saved = RolePrefs.Load();
                if (role == null && !ask) role = saved;
                if (role == null)
                {
                    using (RoleForm rf = new RoleForm())
                    {
                        if (rf.ShowDialog() != DialogResult.OK) return 0;
                        role = rf.Role;
                        RolePrefs.Save(rf.Remember ? role : "");
                    }
                }
                if (role == "B") Application.Run(new QueqiaoB.MainForm());
                else Application.Run(new QueqiaoA.MainForm());
            }

            if (RelaunchArgs != null)
            {
                try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, RelaunchArgs) { UseShellExecute = true }); }
                catch { }
            }
            return 0;
        }

        // 全局互斥体需要管理员权限；拿不到时退回当前登录会话内的互斥体
        private static Mutex NewMutex(out bool created)
        {
            try { return new Mutex(true, "Global\\Queqiao_SingleInstance", out created); }
            catch (UnauthorizedAccessException) { return new Mutex(true, "Queqiao_SingleInstance", out created); }
        }
    }

    // 上次选择的角色，记在程序目录的 queqiao.ini
    internal static class RolePrefs
    {
        private static string IniPath { get { return Path.Combine(AppInfo.Dir, "queqiao.ini"); } }

        // 返回 "A"、"B" 或 null（没有记录）
        internal static string Load()
        {
            try
            {
                foreach (string raw in File.ReadAllLines(IniPath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (!line.StartsWith("role=", StringComparison.OrdinalIgnoreCase)) continue;
                    string v = line.Substring(5).Trim().ToUpperInvariant();
                    return v == "A" || v == "B" ? v : null;
                }
            }
            catch { }
            return null;
        }

        internal static void Save(string role)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# Queqiao");
                sb.AppendLine("role=" + (role ?? ""));
                File.WriteAllText(IniPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
