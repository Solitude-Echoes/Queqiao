using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Queqiao;

namespace QueqiaoB
{
    internal static class BCfg
    {
        internal static string BaseDir = Path.GetDirectoryName(Application.ExecutablePath);
        internal static string IniPath = Path.Combine(BaseDir, "queqiao-b.ini");
        internal static string NicAlias = "";
        internal static string LocalIp = "10.10.10.1";
        internal static int Prefix = 24;
        internal static string LoadWarning;     // ini 里有无效内容时记一句，启动后写进日志

        // 私有链路地址必须是普通的 IPv4 地址：回环、0.x.x.x 都不能写进 sshd_config
        internal static bool IsLinkIp(string ip)
        {
            IPAddress a;
            return IPAddress.TryParse(ip, out a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && !Net.IsIpv4Loopback(a) && !a.ToString().StartsWith("0.");
        }

        internal static void Load()
        {
            if (!File.Exists(IniPath)) return;
            try
            {
                foreach (string raw in File.ReadAllLines(IniPath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "nic") NicAlias = v;
                    else if (k == "ip")
                    {
                        if (IsLinkIp(v)) LocalIp = IPAddress.Parse(v).ToString();
                        else LoadWarning = "ini 里的 ip=" + v + " 不是有效的私有链路地址，已改用 " + LocalIp + "。";
                    }
                    else if (k == "prefix")
                    {
                        int t;
                        if (int.TryParse(v, out t) && t >= 1 && t <= 32) Prefix = t;
                        else LoadWarning = "ini 里的 prefix=" + v + " 无效，已改用 " + Prefix + "。";
                    }
                }
            }
            catch { }
        }

        internal static void Save()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# Queqiao B config");
            sb.AppendLine("nic=" + NicAlias);
            sb.AppendLine("ip=" + LocalIp);
            sb.AppendLine("prefix=" + Prefix);
            try { File.WriteAllText(IniPath, sb.ToString(), new UTF8Encoding(false)); } catch { }
        }
    }

    // sshd_config 的生成与还原：纯文本变换，便于用真实的 sshd -t 验证
    internal static class SshdConfig
    {
        internal const string ServiceName = "sshd";
        internal const string FirewallRule = "Queqiao SSH";
        internal const string AdminKeysRel = "__PROGRAMDATA__/ssh/administrators_authorized_keys";

        // 鹊桥写入的内容放在一对标记之间，整体插入、整体摘除
        private const string Begin = "# >>> Queqiao (auto managed, do not edit) >>>";
        private const string End = "# <<< Queqiao <<<";
        // 标记块里两个标记之间的行数（Build 写入的 5 行指令 + 1 个空行），结束标记丢失时据此有界跳过
        private const int RegionBodyLines = 6;

        // 生成「应用鹊桥之后」的 sshd_config 全文。
        // ListenAddress 这类全局指令必须位于任何 Match 块之前，否则 sshd 会拒绝启动，所以鹊桥接管的
        // 两条全局指令插在第一条 Match 之前；管理员的公钥文件和转发权限紧跟其后 —— 同一关键字出现在
        // 多个命中的 Match 块里时以最先出现的为准，放得靠前才压得过用户原有的同名设置。
        // 可以反复执行，结果幂等。
        internal static string Build(string existing, string listenIp)
        {
            List<string> kept = Filter(Split(existing), true);

            // 第一条 Match 之前都是全局区；没有 Match 就放文件末尾
            int insertAt = kept.Count;
            for (int i = 0; i < kept.Count; i++)
            {
                string t = kept[i].Trim();
                if (t.Length == 0 || t.StartsWith("#")) continue;
                if (IsMatchLine(t)) { insertAt = i; break; }
            }

            List<string> result = new List<string>();
            result.AddRange(kept.GetRange(0, insertAt));
            if (insertAt > 0 && kept[insertAt - 1].Trim().Length > 0) result.Add("");
            result.Add(Begin);
            result.Add("ListenAddress " + listenIp);
            result.Add("PubkeyAuthentication yes");
            result.Add("");
            result.Add("Match Group administrators");
            result.Add("       AuthorizedKeysFile " + AdminKeysRel);
            result.Add("       AllowTcpForwarding yes");
            result.Add(End);
            result.AddRange(kept.GetRange(insertAt, kept.Count - insertAt));
            return Join(result, existing);
        }

        // 去掉鹊桥写入的内容（用于「还原配置」）；用户自己的指令原样保留
        internal static string Remove(string existing)
        {
            List<string> kept = Filter(Split(existing), false);
            while (kept.Count > 0 && kept[kept.Count - 1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
            return kept.Count == 0 ? "" : Join(kept, existing);
        }

        private static List<string> Split(string text)
        {
            List<string> lines = new List<string>();
            if (text != null)
                foreach (string raw in text.Split('\n')) lines.Add(raw.TrimEnd('\r'));
            while (lines.Count > 0 && lines[lines.Count - 1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
            return lines;
        }

        private static string Join(List<string> lines, string original)
        {
            string nl = (original != null && original.Contains("\r\n")) ? "\r\n" : "\n";
            StringBuilder sb = new StringBuilder();
            foreach (string l in lines) { sb.Append(l); sb.Append(nl); }
            return sb.ToString();
        }

        private static bool IsMatchLine(string t)
        {
            return t.StartsWith("Match", StringComparison.OrdinalIgnoreCase) && (t.Length == 5 || char.IsWhiteSpace(t[5]));
        }

        private static bool IsDirective(string t, string name)
        {
            if (!t.StartsWith(name, StringComparison.OrdinalIgnoreCase) || t.Length <= name.Length) return false;
            char c = t[name.Length];
            return char.IsWhiteSpace(c) || c == '=';
        }

        // 鹊桥自己会写入的那几种行；用于结束标记丢失时判断"后面还有没有自己的残留"
        private static bool IsManagedLine(string t)
        {
            return t.Length == 0
                || IsDirective(t, "ListenAddress")
                || t.Equals("PubkeyAuthentication yes", StringComparison.OrdinalIgnoreCase)
                || t.Equals("Match Group administrators", StringComparison.OrdinalIgnoreCase)
                || t.Equals("AllowTcpForwarding yes", StringComparison.OrdinalIgnoreCase)
                || (IsDirective(t, "AuthorizedKeysFile") && t.IndexOf("administrators_authorized_keys", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // takeover=true：接管 ListenAddress / PubkeyAuthentication（旧的全局写法先删掉，稍后在安全位置重新写入）
        private static List<string> Filter(List<string> lines, bool takeover)
        {
            List<string> kept = new List<string>();
            bool matchSeen = false, inRegion = false;
            int budget = 0;
            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (inRegion)
                {
                    if (t.Equals(End, StringComparison.OrdinalIgnoreCase)) { inRegion = false; continue; }
                    // 结束标记丢了：最多只跳过自己写的那几行，宁可多留用户的行（用户配置里也有同样文字的 Match 行）
                    if (budget > 0 && IsManagedLine(t)) { budget--; continue; }
                    inRegion = false;
                }
                if (t.Equals(Begin, StringComparison.OrdinalIgnoreCase)) { inRegion = true; budget = RegionBodyLines; continue; }
                bool comment = t.Length == 0 || t.StartsWith("#");
                if (!comment && IsMatchLine(t)) matchSeen = true;
                if (takeover && !comment && !matchSeen
                    && (IsDirective(t, "ListenAddress") || IsDirective(t, "PubkeyAuthentication"))) continue;
                kept.Add(raw);
            }
            return kept;
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            bool created;
            // Global\ 前缀：整机只允许一个实例（不限登录会话），两个实例会同时改 sshd_config
            using (Mutex m = NewMutex(out created))
            {
                if (!created)
                {
                    MessageBox.Show("鹊桥 B 已经在运行。", "鹊桥 B", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }

        // 全局互斥体需要管理员权限；拿不到时退回当前登录会话内的互斥体
        private static Mutex NewMutex(out bool created)
        {
            try { return new Mutex(true, "Global\\QueqiaoB_SingleInstance", out created); }
            catch (UnauthorizedAccessException) { return new Mutex(true, "QueqiaoB_SingleInstance", out created); }
        }
    }

    internal class MainForm : DpiForm
    {
        private ComboBox cmbNic;
        private TextBox txtIp;
        private TextBox txtPrefix;
        private Label lblSvc;
        private Label lblListen;
        private Label lblPath;
        private TextBox txtKeys;
        private TextBox txtLog;
        private Button btnInstall, btnCfg, btnFw, btnStartSvc, btnStopSvc, btnRestore;
        private System.Windows.Forms.Timer tmrStatus;
        private AppLog log;
        private bool busy;      // 有后台操作在进行

        // 路径集中放在这里，测试时可以整体指到临时目录
        internal static string ProgramDataDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        internal static string SshdConfigDir = Path.Combine(ProgramDataDir, "ssh");
        internal static string SshdConfigPath = Path.Combine(SshdConfigDir, "sshd_config");
        internal static string SshdConfigBackup = Path.Combine(SshdConfigDir, "sshd_config.before-queqiao");
        internal static string AdminKeysPath = Path.Combine(SshdConfigDir, "administrators_authorized_keys");
        internal static string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenSSH");

        private static readonly string[] HostKeyNames = { "ssh_host_rsa_key", "ssh_host_ecdsa_key", "ssh_host_ed25519_key" };

        public MainForm()
        {
            BuildUi();
            log = new AppLog(txtLog, Path.Combine(BCfg.BaseDir, "queqiao-b.log"));
            BCfg.Load();
            LoadCfgToUi();
            RefreshNics();
            LoadKeys();
            RefreshStatus();
            Log("鹊桥 B 已启动。默认的私有链路地址是 10.10.10.1/24（点「应用 IP」生效），SSH 服务只在这个地址上监听。");
            if (BCfg.LoadWarning != null) Log("注意：" + BCfg.LoadWarning);
            if (!Net.IsAdmin()) Log("警告：当前不是管理员权限，安装服务/防火墙可能失败。");
        }

        private void BuildUi()
        {
            Text = "鹊桥 B - 外网出口机";
            Size = new Size(920, 720);
            MinimumSize = Size;
            StartPosition = FormStartPosition.CenterScreen;

            GroupBox g1 = new GroupBox();
            g1.Text = "1. 私有链路网卡（连接 A 的那块网卡）";
            g1.SetBounds(12, 10, 880, 82);
            cmbNic = new ComboBox();
            cmbNic.SetBounds(58, 28, 400, 24);
            cmbNic.DropDownStyle = ComboBoxStyle.DropDownList;
            txtIp = Qq.TextBox(572, 28, 100);
            txtPrefix = Qq.TextBox(716, 28, 40);
            g1.Controls.Add(Qq.Label("网卡", 16, 30, 40, 20));
            g1.Controls.Add(cmbNic);
            g1.Controls.Add(Qq.Button("刷新", 464, 26, 70, 28, delegate(object s, EventArgs e) { RefreshNics(); }));
            g1.Controls.Add(Qq.Label("IP", 548, 30, 24, 20));
            g1.Controls.Add(txtIp);
            g1.Controls.Add(Qq.Label("前缀", 680, 30, 36, 20));
            g1.Controls.Add(txtPrefix);
            g1.Controls.Add(Qq.Button("应用 IP", 764, 26, 100, 28, delegate(object s, EventArgs e) { ApplyNicIp(); }));

            GroupBox g2 = new GroupBox();
            g2.Text = "2. SSH 服务（自动安装、配置、防火墙）";
            g2.SetBounds(12, 100, 880, 170);
            lblSvc = Qq.Label("服务：-", 16, 26, 300, 22);
            lblListen = Qq.Label("监听：-", 330, 26, 540, 22);
            lblPath = Qq.Label("程序：-", 16, 52, 840, 22);
            lblPath.AutoEllipsis = true;
            btnInstall = Qq.Button("安装 / 修复 OpenSSH", 16, 84, 170, 34, delegate(object s, EventArgs e) { OnInstall(); });
            btnInstall.Font = new Font("Microsoft YaHei", 9F, FontStyle.Bold);
            btnCfg = Qq.Button("重新应用配置", 192, 84, 120, 34, delegate(object s, EventArgs e) { ApplyAll(); });
            btnFw = Qq.Button("更新防火墙", 318, 84, 100, 34, delegate(object s, EventArgs e)
            {
                RunInBackground("更新防火墙", delegate { Report(ApplyFirewall()); });
            });
            btnStartSvc = Qq.Button("启动服务", 424, 84, 100, 34, delegate(object s, EventArgs e)
            {
                RunInBackground("启动 SSH 服务", delegate { Report(EnsureService(false)); });
            });
            btnStopSvc = Qq.Button("停止服务", 530, 84, 100, 34, delegate(object s, EventArgs e)
            {
                RunInBackground("停止 SSH 服务", delegate { Report(StopService()); });
            });
            btnRestore = Qq.Button("还原配置", 732, 84, 124, 34, delegate(object s, EventArgs e) { OnRestore(); });
            Label lhint = Qq.Label(
                "顺序：应用 IP → 安装 / 修复 OpenSSH → 保存 A 的公钥 → 启动服务。服务只监听私有链路地址，防火墙只放行该网段。\r\n"
                + "A 端「用户」应填写本机的管理员账户：" + Environment.UserDomainName + "\\" + Environment.UserName,
                16, 124, 840, 40);
            lhint.ForeColor = Color.DimGray;
            g2.Controls.Add(lblSvc);
            g2.Controls.Add(lblListen);
            g2.Controls.Add(lblPath);
            g2.Controls.Add(btnInstall);
            g2.Controls.Add(btnCfg);
            g2.Controls.Add(btnFw);
            g2.Controls.Add(btnStartSvc);
            g2.Controls.Add(btnStopSvc);
            g2.Controls.Add(Qq.Button("刷新状态", 636, 84, 90, 34, delegate(object s, EventArgs e) { RefreshStatus(); }));
            g2.Controls.Add(btnRestore);
            g2.Controls.Add(lhint);

            GroupBox g3 = new GroupBox();
            g3.Text = "3. A 端公钥（从鹊桥 A 的「查看公钥」复制过来）";
            g3.SetBounds(12, 278, 880, 220);
            txtKeys = new TextBox();
            txtKeys.Multiline = true;
            txtKeys.ScrollBars = ScrollBars.Vertical;
            txtKeys.SetBounds(12, 24, 856, 140);
            txtKeys.Font = new Font("Consolas", 9F);
            g3.Controls.Add(txtKeys);
            g3.Controls.Add(Qq.Button("保存公钥", 12, 176, 110, 32, delegate(object s, EventArgs e) { SaveKeys(); }));
            g3.Controls.Add(Qq.Button("重新读取", 128, 176, 100, 32, delegate(object s, EventArgs e) { LoadKeys(); }));
            g3.Controls.Add(Qq.Button("清空", 234, 176, 80, 32, delegate(object s, EventArgs e) { txtKeys.Text = ""; }));

            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.ReadOnly = true;
            txtLog.BackColor = Color.White;
            txtLog.Font = new Font("Consolas", 9F);
            txtLog.SetBounds(12, 508, 880, 164);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            Controls.Add(g1);
            Controls.Add(g2);
            Controls.Add(g3);
            Controls.Add(txtLog);

            // 状态自动刷新，不必每次手点「刷新状态」
            tmrStatus = new System.Windows.Forms.Timer();
            tmrStatus.Interval = 5000;
            tmrStatus.Tick += delegate(object s, EventArgs e) { if (!busy) RefreshStatus(); };
            tmrStatus.Start();

            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (!busy) return;
                e.Cancel = true;
                Msg.Warn("有操作正在进行，请等它结束再关闭。", "鹊桥 B");
            };

            DesignScrollMin = new Size(904, 681);
            Qq.EnableDpiScaling(this);
            Shown += delegate(object s, EventArgs e) { Qq.ClampToScreen(this); };
        }

        private void Log(string msg)
        {
            log.Write(msg);
        }

        // ---------- 线程与界面辅助 ----------

        private void SetButtons(bool enabled)
        {
            btnInstall.Enabled = enabled;
            btnCfg.Enabled = enabled;
            btnFw.Enabled = enabled;
            btnStartSvc.Enabled = enabled;
            btnStopSvc.Enabled = enabled;
            btnRestore.Enabled = enabled;
        }

        // 耗时操作（服务启停、安装、防火墙）一律放后台线程，避免界面卡死
        private void RunInBackground(string what, Action action, Action after)
        {
            if (busy) { Log("上一个操作还在进行，请稍候。"); return; }
            busy = true;
            SetButtons(false);
            Log(what + "…");
            Thread t = new Thread(delegate()
            {
                try { action(); }
                catch (Exception ex) { Log("操作失败: " + ex.Message); }
                Ui(delegate { busy = false; SetButtons(true); RefreshStatus(); if (after != null) after(); });
            });
            t.IsBackground = true;
            t.Start();
        }

        private void RunInBackground(string what, Action action)
        {
            RunInBackground(what, action, null);
        }

        // 后台操作返回 null 表示成功，否则是失败原因：写日志并弹窗
        private void Report(string err)
        {
            if (err == null) return;
            Log("失败：" + err);
            Ui(delegate { Msg.Warn(err, "鹊桥 B"); });
        }

        // ---------- 配置 / 网卡 ----------

        private void LoadCfgToUi()
        {
            txtIp.Text = BCfg.LocalIp;
            txtPrefix.Text = BCfg.Prefix.ToString();
        }

        private void RefreshNics()
        {
            cmbNic.Items.Clear();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    NicItem item = new NicItem(ni.Name, ni.Description);
                    cmbNic.Items.Add(item);
                    if (BCfg.NicAlias.Length > 0 && ni.Name == BCfg.NicAlias) cmbNic.SelectedItem = item;
                }
                if (cmbNic.SelectedIndex < 0 && cmbNic.Items.Count > 0)
                {
                    for (int i = 0; i < cmbNic.Items.Count; i++)
                    {
                        NicItem it = (NicItem)cmbNic.Items[i];
                        if (it.Description.ToLowerInvariant().Contains("usb"))
                        {
                            cmbNic.SelectedIndex = i;
                            break;
                        }
                    }
                    if (cmbNic.SelectedIndex < 0) cmbNic.SelectedIndex = 0;
                }
            }
            catch (Exception ex) { Log("枚举网卡失败: " + ex.Message); }
        }

        private void ApplyNicIp()
        {
            try
            {
                if (cmbNic.SelectedItem == null) { Msg.Warn("请先选择私有网卡。", "鹊桥 B"); return; }
                string alias = ((NicItem)cmbNic.SelectedItem).Alias;
                string ip = txtIp.Text.Trim();
                int prefix;
                if (!int.TryParse(txtPrefix.Text.Trim(), out prefix) || prefix < 1 || prefix > 32)
                { Msg.Warn("前缀无效（1-32）。", "鹊桥 B"); return; }
                IPAddress parsed;
                if (!IPAddress.TryParse(ip, out parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
                    || Net.IsIpv4Loopback(parsed) || parsed.ToString().StartsWith("0."))
                { Msg.Warn("IP 无效：请填写私有链路上的 IPv4 地址（不能是回环地址或 0.x.x.x）。", "鹊桥 B"); return; }
                ip = parsed.ToString();
                Cmd.Result r = Cmd.Run("netsh", string.Format("interface ipv4 set address name=\"{0}\" static {1} {2}", alias, ip, Net.PrefixToMask(prefix)), 20000);
                Log("设置网卡 " + alias + " -> " + ip + "/" + prefix + (r.Output.Length > 0 ? " " + r.Output : ""));
                if (!r.Ok) { Msg.Warn("设置失败：" + r.Output, "鹊桥 B"); return; }
                BCfg.NicAlias = alias; BCfg.LocalIp = ip; BCfg.Prefix = prefix; BCfg.Save();
                txtIp.Text = ip;
                RefreshStatus();
                Msg.Info("已设置。接下来请「重新应用配置」并「启动服务」。", "鹊桥 B");
            }
            catch (Exception ex) { Log("设置 IP 失败: " + ex.Message); }
        }

        // ---------- 安装 ----------

        private static string FindExistingSshd()
        {
            string[] cands =
            {
                Path.Combine(InstallDir, "sshd.exe"),
                Path.Combine(Environment.SystemDirectory, "OpenSSH\\sshd.exe")
            };
            foreach (string c in cands) if (File.Exists(c)) return c;
            return null;
        }

        // 优先用 sshd 旁边的同名工具，其次用系统自带的；都没有时返回 null（不从 PATH 里找：管理员进程不该从路径上加载可执行文件）
        private static string FindTool(string exe)
        {
            string sshd = FindExistingSshd();
            if (sshd != null)
            {
                string beside = Path.Combine(Path.GetDirectoryName(sshd), exe);
                if (File.Exists(beside)) return beside;
            }
            string sys = Path.Combine(Environment.SystemDirectory, "OpenSSH\\" + exe);
            return File.Exists(sys) ? sys : null;
        }

        private static string FindFile(string dir, string name)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                    if (Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase)) return f;
                foreach (string d in Directory.GetDirectories(dir))
                {
                    string r = FindFile(d, name);
                    if (r != null) return r;
                }
            }
            catch { }
            return null;
        }

        private static void CopyDir(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src))
                File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (string d in Directory.GetDirectories(src))
                CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        private void OnInstall()
        {
            string existing = FindExistingSshd();
            if (existing != null)
            {
                Log("已检测到 OpenSSH: " + existing + "，直接应用配置。");
                ApplyAll();
                return;
            }
            string embedded = ExtractEmbeddedZip();
            if (embedded != null)
            {
                Log("使用程序内置的 OpenSSH 安装包（无需联网）。");
                // 安装结束后把释放到临时目录的安装包删掉
                RunInBackground("安装 OpenSSH", delegate { Report(DoInstall(embedded)); },
                    delegate { try { File.Delete(embedded); } catch { } });
                return;
            }
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = "OpenSSH-Win64.zip|OpenSSH-Win64.zip|压缩包|*.zip|所有文件|*.*";
            d.Title = "选择 OpenSSH-Win64.zip（GitHub 上 PowerShell/Win32-OpenSSH 的发布包）";
            if (d.ShowDialog(this) != DialogResult.OK) return;
            InstallFromZip(d.FileName);
        }

        // 把内嵌的安装包释放到临时目录；没有内嵌资源时返回 null
        private static string ExtractEmbeddedZip()
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenSSH-Win64.zip"))
                {
                    if (s == null) return null;
                    string file = Path.Combine(Path.GetTempPath(), "queqiao_openssh_" + Guid.NewGuid().ToString("N") + ".zip");
                    using (FileStream fs = File.Create(file)) { s.CopyTo(fs); }
                    if (new FileInfo(file).Length < 3 * 1024 * 1024) { File.Delete(file); return null; }
                    return file;
                }
            }
            catch { return null; }
        }

        private void InstallFromZip(string zip)
        {
            RunInBackground("安装 OpenSSH", delegate { Report(DoInstall(zip)); });
        }

        // 解压 -> 跑官方 Install-sshd.ps1 -> 写配置 -> 防火墙 -> 启动服务。返回失败原因或 null。
        private string DoInstall(string zip)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "queqiao_ssh_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tmp);
                ZipFile.ExtractToDirectory(zip, tmp);
                string script = FindFile(tmp, "Install-sshd.ps1");
                if (script == null) throw new Exception("压缩包里找不到 Install-sshd.ps1。");
                Directory.CreateDirectory(InstallDir);
                CopyDir(Path.GetDirectoryName(script), InstallDir);
                Log("已复制到 " + InstallDir);
                Cmd.Result r = Cmd.Run("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(InstallDir, "Install-sshd.ps1") + "\"", 180000);
                if (r.Output.Length > 0) Log(r.Output);
                if (!r.Ok) throw new Exception("Install-sshd.ps1 执行失败（退出码 " + r.ExitCode + "）。");
                if (FindExistingSshd() == null) throw new Exception("安装脚本执行完仍找不到 sshd.exe。");
                return ApplyConfigAndStart();
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        // ---------- 配置 / 防火墙 / 服务 ----------

        private void ApplyAll()
        {
            RunInBackground("应用 SSH 配置", delegate { Report(ApplyConfigAndStart()); });
        }

        private string ApplyConfigAndStart()
        {
            string err = ConfigureSshd();
            if (err != null) return err;
            err = ApplyFirewall();
            if (err != null) return err;
            return EnsureService(true);
        }

        // 写 sshd_config 并用 sshd -t 校验；校验不过立即恢复原文件，服务照旧运行
        private string ConfigureSshd()
        {
            string sshd = FindExistingSshd();
            if (sshd == null) return "还没有安装 OpenSSH，请先点「安装 / 修复 OpenSSH」。";
            try
            {
                Directory.CreateDirectory(SshdConfigDir);
                string err;
                if (!EnsureHostKeys(out err)) return err;

                string current = File.Exists(SshdConfigPath) ? File.ReadAllText(SshdConfigPath) : "";
                string next = SshdConfig.Build(current, BCfg.LocalIp);
                if (next == current)
                {
                    Log("sshd_config 已是最新，无需改动。");
                    return null;
                }

                // 第一次改动之前留一份原始配置，「还原配置」时用
                if (current.Length > 0 && !File.Exists(SshdConfigBackup))
                    File.Copy(SshdConfigPath, SshdConfigBackup);
                File.WriteAllText(SshdConfigPath, next, Cmd.Utf8);

                Cmd.Result check = Cmd.Run(sshd, "-t -f \"" + SshdConfigPath + "\"", 20000, Cmd.Utf8);
                if (!check.Ok)
                {
                    File.WriteAllText(SshdConfigPath, current, Cmd.Utf8);
                    if (check.Output.Length > 0) Log(check.Output);
                    return "sshd 不接受新配置，已恢复原文件。";
                }
                Log("sshd_config 已更新并通过 sshd -t 校验：监听 " + BCfg.LocalIp + "，管理员公钥文件 " + AdminKeysPath);
                return null;
            }
            catch (Exception ex) { return "写入 sshd_config 失败：" + ex.Message; }
        }

        // 主机密钥不存在就生成；并把权限收紧到 SYSTEM/管理员（权限过宽 sshd 会拒绝启动）
        private bool EnsureHostKeys(out string err)
        {
            err = null;
            try
            {
                bool any = false;
                foreach (string n in HostKeyNames) if (File.Exists(Path.Combine(SshdConfigDir, n))) any = true;
                if (!any)
                {
                    string keygen = FindTool("ssh-keygen.exe");
                    if (keygen == null) { err = "找不到 ssh-keygen.exe，无法生成主机密钥。"; return false; }
                    Log("生成 SSH 主机密钥…");
                    Cmd.Result r = Cmd.Run(keygen, "-A", 60000, Cmd.Utf8);
                    if (r.Output.Length > 0) Log(r.Output);
                    if (!r.Ok) { err = "生成主机密钥失败。"; return false; }
                }
                foreach (string n in HostKeyNames)
                {
                    string key = Path.Combine(SshdConfigDir, n);
                    if (File.Exists(key)) Qq.TightenKeyAcl(key, false);
                }
                return true;
            }
            catch (Exception ex) { err = "处理主机密钥失败：" + ex.Message; return false; }
        }

        private string ApplyFirewall()
        {
            string subnet = Net.Subnet(BCfg.LocalIp, BCfg.Prefix);
            Cmd.Run("netsh", "advfirewall firewall delete rule name=\"" + SshdConfig.FirewallRule + "\"", 15000);
            Cmd.Result r = Cmd.Run("netsh", string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol=TCP localport=22 remoteip={1}",
                SshdConfig.FirewallRule, subnet), 15000);
            if (!r.Ok)
            {
                Log("防火墙规则添加失败: " + r.Output);
                return "防火墙规则添加失败。";
            }
            Log("防火墙规则已更新：TCP 22 仅允许 " + subnet);
            return null;
        }

        // 服务设为自动启动、失败自动重启；restart=true 时若在运行则重启，否则只在未运行时启动
        private string EnsureService(bool restart)
        {
            Cmd.Result cfg = Cmd.Run("sc.exe", "config " + SshdConfig.ServiceName + " start= auto", 15000);
            if (!cfg.Ok) Log("设置服务自启失败: " + cfg.Output);
            Cmd.Run("sc.exe", "failure " + SshdConfig.ServiceName + " reset= 86400 actions= restart/5000/restart/5000/restart/5000", 15000);
            try
            {
                using (ServiceController sc = new ServiceController(SshdConfig.ServiceName))
                {
                    bool running = sc.Status == ServiceControllerStatus.Running;
                    if (running && !restart) { Log("SSH 服务已在运行。"); return null; }
                    if (running)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    }
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                    Log("SSH 服务已启动（开机自启，异常退出 5 秒后自动重启）。");
                    return null;
                }
            }
            catch (Exception ex)
            {
                // 服务起不来时把 sshd 自己的报错原样带出来，比一句"超时"有用得多
                string detail = "";
                string sshd = FindExistingSshd();
                if (sshd != null)
                {
                    Cmd.Result t = Cmd.Run(sshd, "-t -f \"" + SshdConfigPath + "\"", 20000, Cmd.Utf8);
                    if (!t.Ok) detail = "\r\n" + t.Output;
                }
                return "启动 SSH 服务失败：" + ex.Message + detail;
            }
        }

        private string StopService()
        {
            try
            {
                using (ServiceController sc = new ServiceController(SshdConfig.ServiceName))
                {
                    if (sc.Status != ServiceControllerStatus.Running) return "服务当前未在运行。";
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
                Log("SSH 服务已停止。");
                return null;
            }
            catch (Exception ex) { return "停止服务失败：" + ex.Message; }
        }

        // 撤销鹊桥对 B 机的改动：防火墙规则 + sshd_config（优先用安装前的备份）。OpenSSH 本身不卸载。
        private void OnRestore()
        {
            bool hasBackup = File.Exists(SshdConfigBackup);
            string what = hasBackup
                ? "把 sshd_config 还原为使用鹊桥之前的备份"
                : "移除 sshd_config 中由鹊桥写入的内容（没有找到使用鹊桥之前的备份）";
            if (!Msg.Confirm(
                "将删除「" + SshdConfig.FirewallRule + "」防火墙规则，并" + what + "。\r\n"
                + "OpenSSH 本身不会被卸载；服务正在运行的话会重启一次。\r\n\r\n确定还原吗？", "鹊桥 B")) return;
            RunInBackground("还原配置", delegate
            {
                Cmd.Result fw = Cmd.Run("netsh", "advfirewall firewall delete rule name=\"" + SshdConfig.FirewallRule + "\"", 15000);
                if (!fw.Ok) Log("删除防火墙规则失败: " + fw.Output);
                else Log(NoRuleMatched(fw.Output)
                    ? "防火墙规则「" + SshdConfig.FirewallRule + "」不存在，无需删除。"
                    : "已删除防火墙规则「" + SshdConfig.FirewallRule + "」。");
                if (FindExistingSshd() != null && File.Exists(SshdConfigPath)) Report(RestoreConfigFile());
            });
        }

        // netsh 删除不存在的规则时也返回成功，只会在输出里说明没有匹配的规则
        private static bool NoRuleMatched(string output)
        {
            return output.IndexOf("没有与指定标准相匹配", StringComparison.Ordinal) >= 0
                || output.IndexOf("No rules match", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private string RestoreConfigFile()
        {
            bool fromBackup = File.Exists(SshdConfigBackup);
            string content = fromBackup ? File.ReadAllText(SshdConfigBackup) : SshdConfig.Remove(File.ReadAllText(SshdConfigPath));
            string candidate = SshdConfigPath + ".restore";
            try
            {
                // 先校验再覆盖，避免把正在运行的服务弄瘫
                File.WriteAllText(candidate, content, Cmd.Utf8);
                Cmd.Result check = Cmd.Run(FindExistingSshd(), "-t -f \"" + candidate + "\"", 20000, Cmd.Utf8);
                if (!check.Ok) return "还原后的配置未通过 sshd -t 校验，未覆盖现有配置：\r\n" + check.Output;
                File.Copy(candidate, SshdConfigPath, true);
            }
            finally
            {
                try { File.Delete(candidate); } catch { }
            }
            Log(fromBackup ? "已用安装前的备份还原 sshd_config。" : "已移除 sshd_config 中由鹊桥写入的内容。");
            if (!fromBackup)
                Log("注意：还原后 OpenSSH 恢复默认行为，会监听本机所有网络地址。不再需要 SSH 服务时，请点「停止服务」并在「服务」里把它禁用。");

            // 服务在运行的话重启一次让原配置生效；没在运行就不动它
            bool wasRunning = false;
            try
            {
                using (ServiceController sc = new ServiceController(SshdConfig.ServiceName))
                    wasRunning = sc.Status == ServiceControllerStatus.Running;
            }
            catch { }
            return wasRunning ? EnsureService(true) : null;
        }

        // ---------- 公钥 ----------

        private void LoadKeys()
        {
            try
            {
                txtKeys.Text = File.Exists(AdminKeysPath) ? File.ReadAllText(AdminKeysPath).Trim() : "";
            }
            catch (Exception ex) { Log("读取公钥失败: " + ex.Message); }
        }

        private void SaveKeys()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                int count = 0, skipped = 0;
                foreach (string raw in txtKeys.Lines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    string low = line.ToLowerInvariant();
                    if (low.Contains("ssh-") || low.Contains("ecdsa-") || low.Contains("sk-"))
                    {
                        sb.AppendLine(line);
                        count++;
                    }
                    else skipped++;
                }
                if (count == 0) { Msg.Warn("没有识别到有效的公钥行（每行应包含 ssh-ed25519、ssh-rsa 或 ecdsa- 开头的密钥数据）。", "鹊桥 B"); return; }
                if (skipped > 0) Log("已忽略 " + skipped + " 行不像公钥的内容。");
                Directory.CreateDirectory(SshdConfigDir);
                File.WriteAllText(AdminKeysPath, sb.ToString(), Encoding.ASCII);
                Cmd.Result acl = Qq.TightenKeyAcl(AdminKeysPath, false);
                if (!acl.Ok) Log("收紧公钥文件权限失败: " + acl.Output);
                Log("公钥已保存（" + count + " 行）：" + AdminKeysPath);
                Msg.Info("公钥已保存，立即生效，无需重启服务。", "鹊桥 B");
            }
            catch (Exception ex) { Log("保存公钥失败: " + ex.Message); Msg.Warn("保存公钥失败：" + ex.Message, "鹊桥 B"); }
        }

        // ---------- 状态 ----------

        private void RefreshStatus()
        {
            string ip = txtIp.Text.Trim();
            IPAddress parsed;
            if (!IPAddress.TryParse(ip, out parsed)) ip = BCfg.LocalIp;

            string svc = "未安装";
            try
            {
                using (ServiceController sc = new ServiceController(SshdConfig.ServiceName))
                    svc = ServiceStateText(sc.Status);
            }
            catch { }
            lblSvc.Text = "服务：sshd = " + svc;

            // 只认"恰好监听在私有地址上"；监听在所有地址说明配置没生效，直接提示
            string listen = "未监听";
            try
            {
                foreach (IPEndPoint ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                {
                    if (ep.Port != 22) continue;
                    string a = ep.Address.ToString();
                    if (a == parsed.ToString()) { listen = "正常"; break; }
                    if (a == "0.0.0.0" || a == "::") listen = "监听在所有地址，请重新应用配置";
                }
            }
            catch { }
            lblListen.Text = "监听：" + ip + ":22 = " + listen;
            lblListen.ForeColor = listen == "正常" ? Color.Green : Color.DarkRed;
            lblPath.Text = "程序：" + (FindExistingSshd() ?? "未找到 OpenSSH");
        }

        private static string ServiceStateText(ServiceControllerStatus s)
        {
            switch (s)
            {
                case ServiceControllerStatus.Running: return "运行中";
                case ServiceControllerStatus.Stopped: return "已停止";
                case ServiceControllerStatus.StartPending: return "正在启动";
                case ServiceControllerStatus.StopPending: return "正在停止";
                case ServiceControllerStatus.Paused: return "已暂停";
                case ServiceControllerStatus.PausePending: return "正在暂停";
                case ServiceControllerStatus.ContinuePending: return "正在继续";
                default: return s.ToString();
            }
        }
    }
}
