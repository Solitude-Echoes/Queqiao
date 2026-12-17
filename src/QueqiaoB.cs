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
        internal static string BaseDir = AppInfo.Dir;
        internal static string IniPath = Path.Combine(BaseDir, "queqiao-b.ini");
        internal static string NicAlias = "";
        internal static string LocalIp = "10.10.10.1";
        internal static int Prefix = 24;
        // B 机 SSH 服务监听的端口。A 端的「端口」要填同一个值
        internal static int Port = 22;
        // ini 里有无效内容时记下来，启动后写进日志
        internal static List<string> Warnings = new List<string>();

        // 私有链路地址必须是普通的 IPv4 地址：回环、0.x.x.x 都不能写进 sshd_config
        internal static bool IsLinkIp(string ip)
        {
            IPAddress a;
            return IPAddress.TryParse(ip ?? "", out a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && !Net.IsIpv4Loopback(a) && !a.ToString().StartsWith("0.");
        }

        internal static void Load() { LoadFrom(IniPath); }

        // 从指定文件读取；默认是程序目录的 queqiao-b.ini（测试用临时文件）
        internal static void LoadFrom(string path)
        {
            Warnings.Clear();
            if (!File.Exists(path)) return;
            try
            {
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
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
                        else Warnings.Add("ini 里的 ip=" + v + " 不是有效的私有链路地址，已改用 " + LocalIp + "。");
                    }
                    else if (k == "prefix")
                    {
                        int t;
                        if (int.TryParse(v, out t) && t >= 1 && t <= 32) Prefix = t;
                        else Warnings.Add("ini 里的 prefix=" + v + " 无效，已改用 " + Prefix + "。");
                    }
                    else if (k == "port")
                    {
                        int t;
                        if (int.TryParse(v, out t) && t >= 1 && t <= 65535) Port = t;
                        else Warnings.Add("ini 里的 port=" + v + " 无效，已改用 " + Port + "。");
                    }
                }
            }
            catch (Exception ex) { Warnings.Add("配置 " + path + " 读取失败，已使用默认值：" + ex.Message); }
        }

        // 写回配置；失败时返回原因，调用方负责写进日志
        internal static string Save() { return SaveTo(IniPath); }

        internal static string SaveTo(string path)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# Queqiao B config");
            sb.AppendLine("nic=" + NicAlias);
            sb.AppendLine("ip=" + LocalIp);
            sb.AppendLine("prefix=" + Prefix);
            sb.AppendLine("port=" + Port);
            try { File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false)); return null; }
            catch (Exception ex) { return "配置保存失败（" + path + "）：" + ex.Message; }
        }

        // 回到默认值（测试用）
        internal static void ResetForTest()
        {
            NicAlias = "";
            LocalIp = "10.10.10.1";
            Prefix = 24;
            Port = 22;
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
        // 标记块里两个标记之间的行数：ListenAddress、PubkeyAuthentication、1 个空行、3 行管理员 Match 块，共 6 行；
        // 端口不是 22 时多一行 Port。结束标记丢失时据此有界跳过——行数必须数准：
        // 多算一行会把紧跟着的用户自己的 Match 行当成残留吞掉
        private const int RegionBodyLines = 6;

        // 生成「应用鹊桥之后」的 sshd_config 全文。
        // ListenAddress、Port 这类全局指令必须位于任何 Match 块之前，否则 sshd 会拒绝启动，所以鹊桥接管的
        // 全局指令插在第一条 Match 之前；管理员的公钥文件和转发权限紧跟其后 —— 同一关键字出现在
        // 多个命中的 Match 块里时以最先出现的为准，放得靠前才压得过用户原有的同名设置。
        // 端口是 22（OpenSSH 的默认值）时不写 Port 指令，配置文件保持和 1.0 一样。
        // 可以反复执行，结果幂等。
        internal static string Build(string existing, string listenIp, int port)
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
            if (port != 22) result.Add("Port " + port);
            result.Add("PubkeyAuthentication yes");
            result.Add("");
            result.Add("Match Group administrators");
            result.Add("       AuthorizedKeysFile " + AdminKeysRel);
            result.Add("       AllowTcpForwarding yes");
            result.Add(End);
            result.AddRange(kept.GetRange(insertAt, kept.Count - insertAt));
            return Join(result, existing);
        }

        internal static string Build(string existing, string listenIp) { return Build(existing, listenIp, 22); }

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
                || IsDirective(t, "Port")
                || t.Equals("PubkeyAuthentication yes", StringComparison.OrdinalIgnoreCase)
                || t.Equals("Match Group administrators", StringComparison.OrdinalIgnoreCase)
                || t.Equals("AllowTcpForwarding yes", StringComparison.OrdinalIgnoreCase)
                || (IsDirective(t, "AuthorizedKeysFile") && t.IndexOf("administrators_authorized_keys", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // takeover=true：接管 ListenAddress / Port / PubkeyAuthentication（旧的全局写法先删掉，稍后在安全位置重新写入）
        private static List<string> Filter(List<string> lines, bool takeover)
        {
            List<string> kept = new List<string>();
            bool matchSeen = false, inRegion = false, portSeen = false;
            int budget = 0;
            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (inRegion)
                {
                    if (t.Equals(End, StringComparison.OrdinalIgnoreCase)) { inRegion = false; continue; }
                    // 结束标记丢了：最多只跳过自己写的那几行，宁可多留用户的行（用户配置里也有同样文字的 Match 行）
                    if (budget > 0 && IsManagedLine(t))
                    {
                        if (!portSeen && IsDirective(t, "Port")) { portSeen = true; budget++; }   // 这一块写过端口，比默认多一行
                        budget--;
                        continue;
                    }
                    inRegion = false;
                }
                if (t.Equals(Begin, StringComparison.OrdinalIgnoreCase)) { inRegion = true; budget = RegionBodyLines; portSeen = false; continue; }
                bool comment = t.Length == 0 || t.StartsWith("#");
                if (!comment && IsMatchLine(t)) matchSeen = true;
                if (takeover && !comment && !matchSeen
                    && (IsDirective(t, "ListenAddress") || IsDirective(t, "PubkeyAuthentication") || IsDirective(t, "Port"))) continue;
                kept.Add(raw);
            }
            return kept;
        }
    }

    // B 端主窗口。逻辑在本文件，界面在 QueqiaoB.Ui.cs
    internal partial class MainForm : ShellForm
    {
        private const string Caption = "鹊桥 B";

        // 外部命令的总出口。测试时换成只做记录的假实现，不碰真实的服务和防火墙
        internal static Func<string, string, int, Cmd.Result> Shell = Cmd.Run;

        // 提示 A 端应填的账户（本机的管理员账户）。截图工具换成虚构的示例，免得公开文档里出现真实的机器名
        internal static string AccountHint = Environment.UserDomainName + "\\" + Environment.UserName;

        // 路径集中放在这里，测试时可以整体指到临时目录
        internal static string ProgramDataDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        internal static string SshdConfigDir = Path.Combine(ProgramDataDir, "ssh");
        internal static string SshdConfigPath = Path.Combine(SshdConfigDir, "sshd_config");
        internal static string SshdConfigBackup = Path.Combine(SshdConfigDir, "sshd_config.before-queqiao");
        internal static string AdminKeysPath = Path.Combine(SshdConfigDir, "administrators_authorized_keys");
        internal static string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenSSH");

        private static readonly string[] HostKeyNames = { "ssh_host_rsa_key", "ssh_host_ecdsa_key", "ssh_host_ed25519_key" };

        private System.Windows.Forms.Timer tmrStatus;
        private AppLog log;
        private bool busy;              // 有后台操作在进行
        private string lastSaveError;

        private Cmd.Result Sh(string exe, string args, int timeoutMs) { return Shell(exe, args, timeoutMs); }

        // netsh 子命令的出口（参数是不带 netsh 的那一串）
        private static Func<string, Cmd.Result> Netsh { get { return delegate(string args) { return Shell("netsh", args, 15000); }; } }

        private void Log(string msg)
        {
            if (log != null) log.Write(msg);
        }

        private void ReportSave(string err)
        {
            if (err == null) return;
            if (err != lastSaveError) { lastSaveError = err; Log("警告：" + err); }
        }

        // ---------- 线程与界面辅助 ----------

        private void SetButtons(bool enabled)
        {
            foreach (Button b in new Button[] { btnInstall, btnCfg, btnFw, btnStartSvc, btnStopSvc, btnRestore }) b.Enabled = enabled;
        }

        // 耗时操作（服务启停、安装、防火墙）一律放后台线程，避免界面卡死。
        // after 回到界面线程执行，参数是失败原因（成功时为 null）
        private void RunInBackground(string what, Action action)
        {
            RunInBackground(what, action, null);
        }

        private void RunInBackground(string what, Action action, Action<string> after)
        {
            if (busy) { Log("上一个操作还在进行，请稍候。"); return; }
            busy = true;
            SetButtons(false);
            Log(what + "…");
            Thread t = new Thread(delegate()
            {
                string error = null;
                try { action(); }
                catch (Exception ex) { error = ex.Message; Log("操作失败: " + ex.Message); }
                string err = error;
                Ui(delegate
                {
                    busy = false;
                    SetButtons(true);
                    if (after != null) after(err);
                    RefreshStatus();
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        // 后台操作返回 null 表示成功，否则是失败原因：写日志并弹窗
        private void Report(string err)
        {
            if (err == null) return;
            Log("失败：" + err);
            Ui(delegate { Msg.Warn(err, Caption); });
        }

        // 「切换角色」：清理干净后退出，由入口带着参数重新启动自己
        private void SwitchRole()
        {
            if (busy) { Log("有操作正在进行，请等它结束再切换。"); return; }
            if (!Msg.Confirm("将退出鹊桥，然后重新打开角色选择窗口。\r\n（SSH 服务不受影响，会继续在后台运行。）\r\n\r\n确定切换角色吗？", Caption)) return;
            tmrStatus.Stop();
            tray.Visible = false;
            Close();
            Queqiao.Program.RelaunchArgs = "/role";
        }

        private void ExitApp()
        {
            if (busy) { Msg.Warn("有操作正在进行，请等它结束再退出。", Caption); return; }
            tmrStatus.Stop();
            tray.Visible = false;
            Close();
        }

        // ---------- 配置 / 网卡 ----------

        private void LoadCfgToUi()
        {
            txtIp.Text = BCfg.LocalIp;
            txtPrefix.Text = BCfg.Prefix.ToString();
            txtPort.Text = BCfg.Port.ToString();
        }

        private bool fillingNics;

        private void NicChanged(object s, EventArgs e)
        {
            if (fillingNics) return;
            NicItem it = cmbNic.SelectedItem as NicItem;
            if (it == null) return;
            BCfg.NicAlias = it.Alias;
            ReportSave(BCfg.Save());
            UpdateLinkInfo();
        }

        private void RefreshNics()
        {
            string keep = cmbNic.SelectedItem == null ? BCfg.NicAlias : ((NicItem)cmbNic.SelectedItem).Alias;
            fillingNics = true;
            cmbNic.Items.Clear();
            try
            {
                foreach (NicItem it in Nics.All())
                {
                    cmbNic.Items.Add(it);
                    if (keep.Length > 0 && it.Alias == keep) cmbNic.SelectedItem = it;
                }
                if (cmbNic.SelectedIndex < 0 && cmbNic.Items.Count > 0)
                {
                    for (int i = 0; i < cmbNic.Items.Count; i++)
                        if (((NicItem)cmbNic.Items[i]).LooksUsb) { cmbNic.SelectedIndex = i; break; }
                    if (cmbNic.SelectedIndex < 0) cmbNic.SelectedIndex = 0;
                }
            }
            catch (Exception ex) { Log("枚举网卡失败: " + ex.Message); }
            finally { fillingNics = false; }
            UpdateLinkInfo();
        }

        // 把选中的网卡设成私有链路地址。netsh 最长要等 20 秒，放后台
        private void OnApplyNicIp()
        {
            NicItem it = cmbNic.SelectedItem as NicItem;
            if (it == null) { Msg.Warn("请先选择私有网卡。", Caption); return; }
            string ip, alias = it.Alias;
            int prefix;
            try
            {
                IPAddress parsed;
                if (!IPAddress.TryParse(txtIp.Text.Trim(), out parsed) || !Net.IsRoutableIpv4(txtIp.Text.Trim()))
                    throw new Exception("IP 无效：请填写私有链路上的 IPv4 地址（不能是回环地址或 0.x.x.x）。");
                ip = parsed.ToString();
                if (!int.TryParse(txtPrefix.Text.Trim(), out prefix) || prefix < 1 || prefix > 32) throw new Exception("前缀无效（1-32）。");
            }
            catch (Exception ex) { Msg.Warn(ex.Message, Caption); return; }
            string foreign = ForeignAddresses(it, ip, prefix);
            if (foreign.Length > 0 && !Msg.Confirm(
                "网卡 " + alias + " 上已有其它网段的地址：" + foreign + "\r\n改成 " + ip + "/" + prefix + " 后这些地址会被替换，现有网络可能中断。\r\n\r\n确定继续吗？", Caption)) return;
            RunInBackground("设置网卡 " + alias, delegate
            {
                Cmd.Result r = Sh("netsh", string.Format("interface ipv4 set address name=\"{0}\" static {1} {2}", alias, ip, Net.PrefixToMask(prefix)), 20000);
                if (!r.Ok) throw new Exception(r.Output);
                Log("设置网卡 " + alias + " -> " + ip + "/" + prefix);
                BCfg.NicAlias = alias; BCfg.LocalIp = ip; BCfg.Prefix = prefix;
            }, delegate(string err)
            {
                txtIp.Text = ip;
                ReportSave(BCfg.Save());
                RefreshNics();
                if (err == null) Msg.Info("已设置。接下来请「重新应用配置」并「启动服务」。", Caption);
                else Msg.Warn("设置失败：" + err, Caption);
            });
        }

        // 网卡上不属于私有链路网段的地址，有则返回它们的文字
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

        // 把网卡恢复成自动获取地址（IP 和 DNS）：「应用 IP」的撤销操作
        private void OnApplyDhcp()
        {
            NicItem it = cmbNic.SelectedItem as NicItem;
            if (it == null) { Msg.Warn("请先选择私有网卡。", Caption); return; }
            string alias = it.Alias;
            if (!Msg.Confirm("将把网卡 " + alias + " 恢复为自动获取（IP 和 DNS 都改回 DHCP）。\r\n\r\n确定继续吗？", Caption)) return;
            RunInBackground("恢复自动获取 " + alias, delegate
            {
                Cmd.Result a = Sh("netsh", string.Format("interface ipv4 set address name=\"{0}\" dhcp", alias), 20000);
                Cmd.Result d = Sh("netsh", string.Format("interface ipv4 set dnsservers name=\"{0}\" dhcp", alias), 20000);
                if (!a.Ok) throw new Exception(a.Output);
                Log("网卡 " + alias + " 已恢复为自动获取。" + (d.Ok ? "" : " DNS 未能改回自动：" + d.Output));
            }, delegate(string err)
            {
                RefreshNics();
                if (err == null) Msg.Info("已恢复为自动获取。", Caption);
                else Msg.Warn("恢复失败：" + err, Caption);
            });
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
                RunInBackground("安装 OpenSSH", delegate { Report(DoInstall(embedded)); });
                return;
            }
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = "OpenSSH-Win64.zip|OpenSSH-Win64.zip|压缩包|*.zip|所有文件|*.*";
            d.Title = "选择 OpenSSH-Win64.zip（GitHub 上 PowerShell/Win32-OpenSSH 的发布包）";
            if (d.ShowDialog(this) != DialogResult.OK) return;
            string zip = d.FileName;
            RunInBackground("安装 OpenSSH", delegate { Report(DoInstall(zip)); });
        }

        // 把内嵌的安装包释放到临时目录；没有内嵌资源时返回 null
        private static string ExtractEmbeddedZip()
        {
            string file = null;
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenSSH-Win64.zip"))
                {
                    if (s == null) return null;
                    file = Path.Combine(Path.GetTempPath(), "queqiao_openssh_" + Guid.NewGuid().ToString("N") + ".zip");
                    using (FileStream fs = File.Create(file)) { s.CopyTo(fs); }
                    if (new FileInfo(file).Length < 3 * 1024 * 1024) { File.Delete(file); return null; }
                    return file;
                }
            }
            catch { if (file != null) { try { File.Delete(file); } catch { } } return null; }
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
                Cmd.Result r = Sh("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(InstallDir, "Install-sshd.ps1") + "\"", 180000);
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
            string err = ReadPort();
            if (err != null) { Msg.Warn(err, Caption); return; }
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

        // 界面上的 SSH 端口：合法时写回配置并返回 null，否则返回原因
        private string ReadPort()
        {
            int port;
            if (!int.TryParse(txtPort.Text.Trim(), out port) || port < 1 || port > 65535) return "SSH 端口无效（1-65535）。";
            BCfg.Port = port;
            ReportSave(BCfg.Save());
            return null;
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
                string next = SshdConfig.Build(current, BCfg.LocalIp, BCfg.Port);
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
                Log("sshd_config 已更新并通过 sshd -t 校验：监听 " + BCfg.LocalIp + ":" + BCfg.Port + "，管理员公钥文件 " + AdminKeysPath);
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

        // 防火墙规则：只放行私有链路网段访问 SSH 端口。
        // 同名规则已存在时就地改写（netsh set rule），不存在才新建：任何时刻都不会出现"先删后加"的那个没有规则的空档
        private string ApplyFirewall()
        {
            string subnet = Net.Subnet(BCfg.LocalIp, BCfg.Prefix);
            string err = Firewall.Upsert(Netsh, SshdConfig.FirewallRule, "in", "allow", "TCP", "localport=" + BCfg.Port + " remoteip=" + subnet);
            if (err != null)
            {
                Log("防火墙规则更新失败: " + err);
                return "防火墙规则更新失败。";
            }
            Log("防火墙规则已就绪：TCP " + BCfg.Port + " 仅允许 " + subnet);
            return null;
        }

        // 服务设为自动启动、失败自动重启；restart=true 时若在运行则重启，否则只在未运行时启动
        private string EnsureService(bool restart)
        {
            Cmd.Result cfg = Sh("sc.exe", "config " + SshdConfig.ServiceName + " start= auto", 15000);
            if (!cfg.Ok) Log("设置服务自启失败: " + cfg.Output);
            Sh("sc.exe", "failure " + SshdConfig.ServiceName + " reset= 86400 actions= restart/5000/restart/5000/restart/5000", 15000);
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
                + "OpenSSH 本身不会被卸载；服务正在运行的话会重启一次。\r\n\r\n确定还原吗？", Caption)) return;
            RunInBackground("还原配置", delegate
            {
                bool existed;
                string fwErr = Firewall.Remove(Netsh, SshdConfig.FirewallRule, out existed);
                if (fwErr != null) Log(fwErr);
                else Log(existed ? "已删除防火墙规则「" + SshdConfig.FirewallRule + "」。" : "防火墙规则「" + SshdConfig.FirewallRule + "」不存在，无需删除。");
                if (FindExistingSshd() != null && File.Exists(SshdConfigPath)) Report(RestoreConfigFile());
            });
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

        // 从文件导入公钥（A 端「导出公钥」生成的 queqiao-a.pub，用 U 盘拷过来）：只取像公钥的行，追加到输入框，不重复。
        // 返回新增的行数
        internal int ImportKeysFrom(string path)
        {
            int added = 0;
            StringBuilder sb = new StringBuilder(txtKeys.Text.TrimEnd());
            // 已经有的公钥（输入框里的，加上本次导入里出现过的），同一个文件里重复的行只要一次
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string have in txtKeys.Lines) seen.Add(have.Trim());
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                string low = line.ToLowerInvariant();
                if (line.Length == 0 || line.StartsWith("#") || !(low.Contains("ssh-") || low.Contains("ecdsa-") || low.Contains("sk-"))) continue;
                if (!seen.Add(line)) continue;
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(line);
                added++;
            }
            txtKeys.Text = sb.ToString();
            return added;
        }

        private void OnImportKeys()
        {
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = "公钥文件|*.pub;*.txt;*.*|所有文件|*.*";
            d.Title = "选择 A 端导出的公钥文件（queqiao-a.pub）";
            if (d.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                int added = ImportKeysFrom(d.FileName);
                Log("从 " + d.FileName + " 导入公钥：新增 " + added + " 行。");
                if (added == 0) Msg.Info("这个文件里没有新的公钥（内容已经在列表里，或者文件里没有公钥行）。", Caption);
                else Msg.Info("已导入 " + added + " 行公钥。点「保存公钥」让它生效。", Caption);
            }
            catch (Exception ex) { Log("导入公钥失败: " + ex.Message); Msg.Warn("导入公钥失败：" + ex.Message, Caption); }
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
                if (count == 0) { Msg.Warn("没有识别到有效的公钥行（每行应包含 ssh-ed25519、ssh-rsa 或 ecdsa- 开头的密钥数据）。", Caption); return; }
                if (skipped > 0) Log("已忽略 " + skipped + " 行不像公钥的内容。");
                Directory.CreateDirectory(SshdConfigDir);
                File.WriteAllText(AdminKeysPath, sb.ToString(), Encoding.ASCII);
                Cmd.Result acl = Qq.TightenKeyAcl(AdminKeysPath, false);
                if (!acl.Ok) Log("收紧公钥文件权限失败: " + acl.Output);
                Log("公钥已保存（" + count + " 行）：" + AdminKeysPath);
                Msg.Info("公钥已保存，立即生效，无需重启服务。", Caption);
            }
            catch (Exception ex) { Log("保存公钥失败: " + ex.Message); Msg.Warn("保存公钥失败：" + ex.Message, Caption); }
        }

        // ---------- 状态 ----------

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

        private static bool ServiceRunning()
        {
            try
            {
                using (ServiceController sc = new ServiceController(SshdConfig.ServiceName))
                    return sc.Status == ServiceControllerStatus.Running;
            }
            catch { return false; }
        }

        // 已建立的 SSH 会话数（监听端口上状态为已连接的连接）
        private static int SessionCount(int port)
        {
            try
            {
                int n = 0;
                foreach (TcpConnectionInformation c in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
                    if (c.State == TcpState.Established && (c.LocalEndPoint.Port == port || c.RemoteEndPoint.Port == port)) n++;
                return n;
            }
            catch { return 0; }
        }

        // 当前监听状态：normal = 恰好监听在私有地址上；all = 监听在所有地址；none = 没监听
        private static string ListenState(string ip, int port)
        {
            string state = "none";
            try
            {
                foreach (IPEndPoint ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                {
                    if (ep.Port != port) continue;
                    string a = ep.Address.ToString();
                    if (a == ip) return "normal";
                    if (a == "0.0.0.0" || a == "::") state = "all";
                }
            }
            catch { }
            return state;
        }

        private void RefreshStatus()
        {
            int port = BCfg.Port;
            int shown;
            if (int.TryParse(txtPort.Text.Trim(), out shown) && shown >= 1 && shown <= 65535) port = shown;
            string ip = txtIp.Text.Trim();
            IPAddress parsed;
            ip = IPAddress.TryParse(ip, out parsed) ? parsed.ToString() : BCfg.LocalIp;

            string svc = "未安装";
            try
            {
                using (ServiceController sc = new ServiceController(SshdConfig.ServiceName))
                    svc = ServiceStateText(sc.Status);
            }
            catch { }
            bool running = svc == "运行中";
            lblSvc.Text = "服务：sshd = " + svc;

            // 只认"恰好监听在私有地址上"；监听在所有地址说明配置没生效，直接提示
            string listen = ListenState(ip, port);
            string text = listen == "normal" ? "正常" : listen == "all" ? "监听在所有地址，请重新应用配置" : "未监听";
            lblListen.Text = "监听：" + ip + ":" + port + " = " + text;
            lblListen.ForeColor = listen == "normal" ? Theme.Success : Theme.Danger;
            lblPath.Text = "程序：" + (FindExistingSshd() ?? "未找到 OpenSSH");

            lblSvcState.Text = "SSH 服务：" + svc;
            lblConnHint.Text = "监听 " + ip + ":" + port + " " + (listen == "normal" ? "正常" : text);
            lblConnHint.ForeColor = listen == "normal" ? Theme.Success : Theme.Sub;
            SetHead(running ? "SSH 服务运行中" : "服务未运行", running ? Theme.Success : Theme.Sub, running);
            if (ring.Mode != ActivityRing.RingState.Starting) ring.Mode = running ? ActivityRing.RingState.Running : ActivityRing.RingState.Stopped;
            UpdateLinkInfo();
        }

        // 连接信息：网卡当前地址、网关、防火墙放行的网段、A 端要填的内容
        private void UpdateLinkInfo()
        {
            try
            {
                NicItem it = cmbNic.SelectedItem as NicItem;
                string nic = it == null ? "未选择网卡" : it.Alias + "：" + (it.IPv4.Count > 0 ? string.Join(", ", it.IPv4.ToArray()) : "无地址")
                    + (it.Gateways.Count > 0 ? "，网关 " + string.Join(", ", it.Gateways.ToArray()) : "");
                lblLinkInfo.Text = "网卡  " + nic + "\r\n防火墙放行  " + Net.Subnet(txtIp.Text.Trim(), BCfg.Prefix) + " 访问 TCP " + txtPort.Text.Trim()
                    + "\r\nA 端应填  B 地址 " + txtIp.Text.Trim() + "，端口 " + txtPort.Text.Trim() + "，用户 " + AccountHint;
            }
            catch { }
        }

        private int statusTicks;

        private void StatusTick()
        {
            if (busy) return;
            int sessions = SessionCount(BCfg.Port);
            lblSessions.Text = "SSH 会话  " + sessions;
            spark.Push(sessions);
            if (++statusTicks % 5 == 0) RefreshStatus();
        }
    }
}
