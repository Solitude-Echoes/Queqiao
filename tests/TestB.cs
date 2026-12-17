using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Queqiao;
using QueqiaoB;

namespace QTest
{
    // B 端测试：sshd_config 生成用真实 sshd 校验（含 SSH 端口）、在临时 ProgramData 里跑真实的配置流程、
    // 防火墙规则的就地更新、公钥文件与导入、真实登录、界面排版
    internal static class TestB
    {
        internal static string OpenSsh;     // 测试用 OpenSSH 目录（含 sshd.exe）
        internal static string ShotDir;     // 截图输出目录
        private const int SshPort = 2222;
        private static Process server;
        private static string hostKey;      // 只用于 sshd -T 校验的主机密钥

        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            OpenSsh = args[0];
            ShotDir = args[1];
            string root = Path.Combine(Path.GetTempPath(), "qq_test_b_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            T.Init(root);

            // B 端的所有路径指到临时目录；PROGRAMDATA 环境变量让 sshd / ssh-keygen 也落在临时目录里
            string pd = Path.Combine(root, "pd");
            Directory.CreateDirectory(pd);
            Environment.SetEnvironmentVariable("PROGRAMDATA", pd);
            MainForm.ProgramDataDir = pd;
            MainForm.SshdConfigDir = Path.Combine(pd, "ssh");
            MainForm.SshdConfigPath = Path.Combine(MainForm.SshdConfigDir, "sshd_config");
            MainForm.SshdConfigBackup = Path.Combine(MainForm.SshdConfigDir, "sshd_config.before-queqiao");
            MainForm.AdminKeysPath = Path.Combine(MainForm.SshdConfigDir, "administrators_authorized_keys");
            MainForm.InstallDir = OpenSsh;      // 让 FindExistingSshd 找到测试目录里的 sshd.exe
            MainForm.Shell = FakeShell.Run;     // netsh / sc.exe 只记录：测试不碰真实的防火墙和服务
            Theme.Simulate = true;              // 排版检查按指定的比例来
            Nics.Provider = SampleNics;

            try
            {
                Application.EnableVisualStyles();
                // 界面线程上的异常默认会弹出模态框（表现为卡死），这里改为记录成失败
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    T.Check("界面线程未处理异常: " + e.Exception.Message, false, e.Exception.ToString());
                };
                hostKey = Path.Combine(root, "check_host_key");
                Cmd.Run(Path.Combine(OpenSsh, "ssh-keygen.exe"), "-q -t ed25519 -N \"\" -f \"" + hostKey + "\"", 20000, Cmd.Utf8);
                T.Section("sshd_config 生成（每份都用真实 sshd 校验）");
                ConfigGen();
                T.Section("配置流程：临时 ProgramData + 真实 sshd -t");
                Configure();
                T.Section("防火墙规则：就地更新");
                Firewall();
                T.Section("公钥文件 + 导入 + 真实登录");
                KeysAndLogin();
                T.Section("界面：100% 缩放");
                Ui(96f, "b_100.png");
                T.Section("界面：模拟 150% 缩放");
                Ui(64f, "b_150.png");
            }
            catch (Exception ex)
            {
                T.Check("未处理异常: " + ex.Message, false, ex.ToString());
            }
            finally
            {
                StopServer();
                try { Directory.Delete(root, true); } catch { }
            }
            T.Section("收尾");
            T.Check("没有残留 sshd.exe", Process.GetProcessesByName("sshd").Length == 0);
            return T.Finish();
        }

        // ---------- 辅助 ----------

        private static List<NicItem> SampleNics()
        {
            List<NicItem> l = new List<NicItem>();
            NicItem lan = new NicItem("以太网", "Intel(R) Ethernet Connection (7) I219-V");
            lan.Up = true; lan.Wired = true; lan.IPv4.Add("10.20.34.23"); lan.Prefix.Add(24); lan.Gateways.Add("10.20.34.1"); lan.Dns.Add("10.20.34.1");
            l.Add(lan);
            NicItem usb = new NicItem("USB 千兆网卡", "Realtek USB Gigabit Ethernet");
            usb.Up = true; usb.Wired = true; usb.IPv4.Add("10.10.10.1"); usb.Prefix.Add(24);
            l.Add(usb);
            return l;
        }

        private static string DefaultConfig()
        {
            return File.ReadAllText(Path.Combine(OpenSsh, "sshd_config_default"));
        }

        // 把一份配置交给真实的 sshd -T 校验（-h 提供主机密钥，extra 可加 -C 模拟已登录用户）
        private static Cmd.Result SshdT(string config, string extra)
        {
            string file = Path.Combine(T.Root, "check.conf");
            File.WriteAllText(file, config, Cmd.Utf8);
            return Cmd.Run(Path.Combine(OpenSsh, "sshd.exe"), "-T -f \"" + file + "\" -h \"" + hostKey + "\" " + extra, 20000, Cmd.Utf8);
        }

        private static string AsAdmin()
        {
            return "-C user=" + Environment.UserName + ",host=pc,addr=127.0.0.1";
        }

        private static void ContainsLine(Cmd.Result r, string expected)
        {
            T.Check("有效配置包含: " + expected, ("\n" + r.Output.Replace("\r", "")).Contains("\n" + expected + "\n"));
        }

        private static bool Near(double actual, double expected)
        {
            return Math.Abs(actual - expected) <= 2;
        }

        private static string FirstCall(string part)
        {
            foreach (string c in FakeShell.Joined.Split('\n'))
                if (c.Contains(part)) return c;
            return "";
        }

        private static void StopServer()
        {
            if (server != null)
            {
                try { if (!server.HasExited) server.Kill(); } catch { }
                server = null;
            }
        }

        private static string LogText(MainForm f)
        {
            return ((TextBox)T.Get(f, "txtLog")).Text;
        }

        // ---------- sshd_config 生成 ----------

        private static void ConfigGen()
        {
            string def = DefaultConfig();

            // 0) 复现原始缺陷：旧版本把 ListenAddress 追加在 Match 块之后，sshd 直接拒绝
            string broken = def + "ListenAddress 10.10.10.1\nPubkeyAuthentication yes\n";
            Cmd.Result rb = SshdT(broken, "");
            T.Check("复现原缺陷：ListenAddress 落在 Match 块之后时 sshd 拒绝配置",
                !rb.Ok && rb.Output.Contains("not allowed within a Match block"), rb.Output);

            // 1) 全新机器：没有现成配置
            string a = SshdConfig.Build("", "10.10.10.1");
            Cmd.Result ra = SshdT(a, "");
            T.Check("空配置 → 有效", ra.Ok, ra.Output);
            ContainsLine(ra, "listenaddress 10.10.10.1:22");
            ContainsLine(ra, "pubkeyauthentication yes");

            // 2) 官方默认配置（末尾带 Match Group administrators）
            string b = SshdConfig.Build(def, "10.10.10.1");
            Cmd.Result r = SshdT(b, AsAdmin());
            T.Check("官方默认配置 → 有效", r.Ok, r.Output);
            ContainsLine(r, "listenaddress 10.10.10.1:22");
            ContainsLine(r, "authorizedkeysfile __PROGRAMDATA__/ssh/administrators_authorized_keys");

            // 3) 幂等：反复应用结果相同且始终有效（原缺陷的第二次调用场景）
            T.Check("空配置上幂等", SshdConfig.Build(a, "10.10.10.1") == a);
            T.Check("再次应用结果不变（幂等）", SshdConfig.Build(b, "10.10.10.1") == b);
            T.Check("在自己生成的配置上再应用 → 有效", SshdT(SshdConfig.Build(a, "10.10.10.1"), "").Ok);

            // 4) 带"脏"内容的配置：用户自己的 ListenAddress / PubkeyAuthentication / Match 块。
            //    用户原有的 Match Group administrators 把转发关了、公钥文件指向别处 —— 鹊桥的设置必须压得过它
            string messy = "# user config\nListenAddress 0.0.0.0\nPubkeyAuthentication no\nPort 22\n\n"
                + "Match Group administrators\n    AuthorizedKeysFile .ssh/authorized_keys\n    AllowTcpForwarding no\n\n"
                + "Match User alice\n    AllowTcpForwarding no\n";
            string m = SshdConfig.Build(messy, "10.10.10.1");
            Cmd.Result rm = SshdT(m, AsAdmin());
            T.Check("带自定义 Match 块的配置 → 有效", rm.Ok, rm.Output);
            ContainsLine(rm, "listenaddress 10.10.10.1:22");
            T.Check("旧的 ListenAddress 0.0.0.0 被接管", !rm.Output.Contains("0.0.0.0:22"));
            ContainsLine(rm, "pubkeyauthentication yes");
            ContainsLine(rm, "authorizedkeysfile __PROGRAMDATA__/ssh/administrators_authorized_keys");
            ContainsLine(rm, "allowtcpforwarding yes");
            T.Check("脏配置上幂等", SshdConfig.Build(m, "10.10.10.1") == m);
            T.Check("用户自己的内容原样保留", m.Contains("# user config") && m.Contains("Match User alice"));

            // 4b) SSH 端口可配（K7）：写进标记块，真实 sshd 只在这一个端口监听；反复应用幂等
            string m2222 = SshdConfig.Build(messy, "10.10.10.1", 2222);
            Cmd.Result rp = SshdT(m2222, AsAdmin());
            T.Check("端口 2222 的配置 → 有效", rp.Ok, rp.Output);
            ContainsLine(rp, "listenaddress 10.10.10.1:2222");
            T.Check("端口 2222：只监听这一个端口", CountOf("\n" + rp.Output.Replace("\r", ""), "\nport ") == 1, rp.Output);
            T.Check("端口 2222：幂等", SshdConfig.Build(m2222, "10.10.10.1", 2222) == m2222);
            T.Check("端口 2222 → 22：Port 指令被摘掉", SshdConfig.Build(m2222, "10.10.10.1", 22) == m);
            T.Check("端口 22 → 2222 → 22 回到原样", SshdConfig.Build(SshdConfig.Build(m, "10.10.10.1", 2222), "10.10.10.1", 22) == m);

            // 5) 结束标记丢失：下一次应用应自动修好
            string corrupted = m.Replace("# <<< Queqiao <<<\n", "");
            T.Check("结束标记丢失后再次应用能修复", corrupted != m && SshdConfig.Build(corrupted, "10.10.10.1") == m);
            T.Check("带端口的块：结束标记丢失后同样能修复", SshdConfig.Build(m2222.Replace("# <<< Queqiao <<<\n", ""), "10.10.10.1", 2222) == m2222);

            // 6) 还原
            string removed = SshdConfig.Remove(m);
            T.Check("还原后不再含鹊桥标记", !removed.Contains(">>> Queqiao") && !removed.Contains("<<< Queqiao"));
            T.Check("还原后仍有效", SshdT(removed, "").Ok);
            Cmd.Result rr = SshdT(removed, AsAdmin());
            T.Check("还原后监听地址不再是鹊桥设置的", !rr.Output.Contains("listenaddress 10.10.10.1:22"));
            T.Check("还原后用户原有的管理员设置原样回来", rr.Output.Contains("authorizedkeysfile .ssh/authorized_keys") && rr.Output.Contains("allowtcpforwarding no"));
            T.Check("在自己生成的配置上还原得到空配置", SshdConfig.Remove(a) == "");
            T.Check("带端口的配置还原后不再有 Port 指令", !SshdConfig.Remove(m2222).Contains("\nPort 2222"));
        }

        private static int CountOf(string text, string part)
        {
            int n = 0;
            for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
            return n;
        }

        // ---------- 配置流程 ----------

        private static void Configure()
        {
            BCfg.ResetForTest();
            BCfg.LocalIp = "10.10.10.1";
            MainForm f = new MainForm();     // 构造本身不应抛异常
            string sshd = Path.Combine(OpenSsh, "sshd.exe");

            // 1) 全新机器：没有配置、没有主机密钥
            string err = (string)T.Call(f, "ConfigureSshd");
            T.Check("全新机器：ConfigureSshd 成功", err == null, err);
            T.Check("主机密钥已生成",
                File.Exists(Path.Combine(MainForm.SshdConfigDir, "ssh_host_rsa_key"))
                && File.Exists(Path.Combine(MainForm.SshdConfigDir, "ssh_host_ecdsa_key"))
                && File.Exists(Path.Combine(MainForm.SshdConfigDir, "ssh_host_ed25519_key")));
            Cmd.Result t = Cmd.Run(sshd, "-t -f \"" + MainForm.SshdConfigPath + "\"", 20000, Cmd.Utf8);
            T.Check("写出的配置通过 sshd -t（默认主机密钥路径）", t.Ok, t.Output);
            ContainsLine(Cmd.Run(sshd, "-T -f \"" + MainForm.SshdConfigPath + "\"", 20000, Cmd.Utf8), "listenaddress 10.10.10.1:22");

            // 1b) 改端口（K7）：配置里的 Port 跟着改，仍然有效
            BCfg.Port = 2222;
            err = (string)T.Call(f, "ConfigureSshd");
            T.Check("改端口：ConfigureSshd 成功，配置里有 Port", err == null && File.ReadAllText(MainForm.SshdConfigPath).Contains("\nPort 2222\n"), err);
            Cmd.Result tp = Cmd.Run(sshd, "-T -f \"" + MainForm.SshdConfigPath + "\"", 20000, Cmd.Utf8);
            T.Check("改端口：真实 sshd 在 10.10.10.1:2222 监听", tp.Ok && tp.Output.Contains("listenaddress 10.10.10.1:2222"), tp.Output);
            BCfg.Port = 22;
            err = (string)T.Call(f, "ConfigureSshd");
            T.Check("改回 22：Port 指令移除", err == null && !File.ReadAllText(MainForm.SshdConfigPath).Contains("Port 2222"), err);

            // 2) 再点一次「重新应用配置」：原缺陷的触发点，现在应当什么也不改
            string first = File.ReadAllText(MainForm.SshdConfigPath);
            string err2 = (string)T.Call(f, "ConfigureSshd");
            T.Check("再次应用：成功且文件不变（原缺陷的触发点）", err2 == null && File.ReadAllText(MainForm.SshdConfigPath) == first, err2);

            // 3) 机器上已装过 OpenSSH：先备份原始配置再修改，用户自己的行保留
            Directory.Delete(MainForm.SshdConfigDir, true);
            Directory.CreateDirectory(MainForm.SshdConfigDir);
            string existing = "# existing install\nPort 22\nPubkeyAuthentication no\nMatch Group administrators\n    AuthorizedKeysFile .ssh/auth\n";
            File.WriteAllText(MainForm.SshdConfigPath, existing);
            string err3 = (string)T.Call(f, "ConfigureSshd");
            string now = File.ReadAllText(MainForm.SshdConfigPath);
            T.Check("已有配置的机器：ConfigureSshd 成功", err3 == null, err3);
            T.Check("安装前的原始配置已备份", File.Exists(MainForm.SshdConfigBackup) && File.ReadAllText(MainForm.SshdConfigBackup) == existing);
            T.Check("用户原有的行仍在", now.Contains("# existing install"));
            T.Check("已有配置的机器上写出的配置有效", Cmd.Run(sshd, "-t -f \"" + MainForm.SshdConfigPath + "\"", 20000, Cmd.Utf8).Ok);

            // 4) 新配置不被接受时回滚：把监听地址写成非法值
            string before = now;
            BCfg.LocalIp = "not an ip";
            string err4 = (string)T.Call(f, "ConfigureSshd");
            T.Check("非法配置：返回失败并恢复原文件", err4 != null && File.ReadAllText(MainForm.SshdConfigPath) == before, err4);
            BCfg.LocalIp = "10.10.10.1";

            // 5) 还原配置
            string err5 = (string)T.Call(f, "RestoreConfigFile");
            T.Check("还原配置：回到安装前的内容", err5 == null && File.ReadAllText(MainForm.SshdConfigPath) == existing, err5);
            T.Check("还原后用户原有的 Port 行也回来了", File.ReadAllText(MainForm.SshdConfigPath).Contains("Port 22"));
        }

        // ---------- 防火墙规则 ----------

        private static void Firewall()
        {
            BCfg.ResetForTest();
            BCfg.LocalIp = "10.10.10.1";
            MainForm f = new MainForm();
            string target = "set rule name=\"Queqiao SSH\" new dir=in action=allow protocol=TCP localport=22 remoteip=10.10.10.0/24";
            string add = "add rule name=\"Queqiao SSH\" dir=in action=allow protocol=TCP localport=22 remoteip=10.10.10.0/24";

            // 1) 规则还不存在：先试就地更新（netsh 说没有匹配），再新建
            FakeShell.Reset();
            string err = (string)T.Call(f, "ApplyFirewall");
            T.Check("规则不存在：新建，只放行私有链路网段访问 SSH 端口", err == null && FakeShell.Count(add) == 1, err ?? FakeShell.Joined);
            T.Check("规则不存在：先试过一次就地更新", FakeShell.Count("set rule name=\"Queqiao SSH\"") == 1
                && FakeShell.Joined.IndexOf("set rule", StringComparison.Ordinal) < FakeShell.Joined.IndexOf("add rule", StringComparison.Ordinal), FakeShell.Joined);

            // 2) 规则已存在（K2 的场景）：只做一次就地更新，全程没有任何删除动作，不存在"没有规则"的空档
            FakeShell.Reset();
            FakeShell.SeedRule("Queqiao SSH");
            err = (string)T.Call(f, "ApplyFirewall");
            T.Check("规则已存在：只做一次就地更新", err == null && FakeShell.Count(target) == 1 && FakeShell.Count("add rule") == 0, err ?? FakeShell.Joined);
            T.Check("规则已存在：全程没有删除动作（不再先删后加）", FakeShell.Count("delete rule") == 0, FakeShell.Joined);

            // 3) 端口可配（K7）：防火墙跟着放行新端口
            FakeShell.Reset();
            FakeShell.SeedRule("Queqiao SSH");
            BCfg.Port = 2222;
            err = (string)T.Call(f, "ApplyFirewall");
            T.Check("改端口后：规则就地更新为放行新端口", err == null && FakeShell.Joined.Contains("localport=2222 remoteip=10.10.10.0/24"), err ?? FakeShell.Joined);
            BCfg.Port = 22;

            // 4) 更新失败：返回原因
            Func<string, string, int, Cmd.Result> failing = delegate(string exe, string a, int ms) { return new Cmd.Result { ExitCode = 1, Output = "拒绝访问。" }; };
            MainForm.Shell = failing;
            err = (string)T.Call(f, "ApplyFirewall");
            T.Check("更新失败：返回失败，不假装成功", err != null && err.Contains("防火墙规则更新失败"), err);
            MainForm.Shell = FakeShell.Run;
        }

        // ---------- 公钥文件 + 导入 + 真实登录 ----------

        private static int AceCount(string path)
        {
            int n = 0;
            foreach (string line in Cmd.Run("icacls.exe", "\"" + path + "\"", 15000).Output.Split('\n'))
                if (line.Contains(":(")) n++;
            return n;
        }

        private static bool PortOpen(int port)
        {
            try
            {
                using (System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(300)) return false;
                    c.EndConnect(ar);
                }
                return true;
            }
            catch { return false; }
        }

        private static void KeysAndLogin()
        {
            string dir = T.Scratch("login");
            string keygen = Path.Combine(OpenSsh, "ssh-keygen.exe");
            string ssh = Path.Combine(OpenSsh, "ssh.exe");
            string allowed = Path.Combine(dir, "allowed"), denied = Path.Combine(dir, "denied");
            Cmd.Run(keygen, "-q -t ed25519 -N \"\" -f \"" + allowed + "\"", 20000, Cmd.Utf8);
            Cmd.Run(keygen, "-q -t ed25519 -N \"\" -f \"" + denied + "\"", 20000, Cmd.Utf8);
            Qq.TightenKeyAcl(allowed, true);
            Qq.TightenKeyAcl(denied, true);

            // SaveKeys：公钥框里混着注释和无效行
            MainForm f = new MainForm();
            TextBox box = (TextBox)T.Get(f, "txtKeys");
            string pub = File.ReadAllText(allowed + ".pub").Trim();
            box.Text = "# 运维备注\r\nthis is not a key\r\n" + pub + "\r\n";
            T.Call(f, "SaveKeys");
            T.Check("SaveKeys 只写入有效公钥行", File.ReadAllText(MainForm.AdminKeysPath).Trim() == pub, File.ReadAllText(MainForm.AdminKeysPath));
            T.Check("公钥文件权限收紧到 2 个主体（SYSTEM/管理员）", AceCount(MainForm.AdminKeysPath) == 2, AceCount(MainForm.AdminKeysPath) + " 条");

            // 从文件导入（A 端「导出公钥」生成的文件）：只取公钥行，重复的只要一次
            box.Text = "";
            string file = Path.Combine(dir, "queqiao-a.pub");
            string second = "ssh-rsa AAAAB3NzaC1yc2EAAAADAQABAAABgQDExampleExampleExampleExample second@a-machine";
            File.WriteAllText(file, "# A 机\n" + pub + "\n" + pub + "\nnot a key\n" + second + "\n");
            int n = f.ImportKeysFrom(file);
            T.Check("从文件导入公钥：只取公钥行，重复的只要一次", n == 2 && box.Lines.Length == 2 && box.Lines[0] == pub, n + " 行");
            T.Check("再次导入同一文件：没有新增", f.ImportKeysFrom(file) == 0 && box.Lines.Length == 2);
            box.Text = pub + "\r\n" + second + "\r\n";
            T.Call(f, "SaveKeys");

            // 服务端：和 B 机上一样的 Match 块结构，只是改成监听本机测试端口
            foreach (string k in new string[] { "ssh_host_rsa_key", "ssh_host_ecdsa_key", "ssh_host_ed25519_key" })
                Qq.TightenKeyAcl(Path.Combine(MainForm.SshdConfigDir, k), true);
            string cfg = Path.Combine(dir, "sshd_config");
            File.WriteAllText(cfg, "Port " + SshPort + "\n" + SshdConfig.Build(DefaultConfig(), "127.0.0.1"), Cmd.Utf8);
            StopServer();
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(OpenSsh, "sshd.exe"), "-f \"" + cfg + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            server = new Process();
            server.StartInfo = psi;
            server.Start();
            T.Check("测试 sshd 已监听 " + SshPort, T.PumpUntil(delegate { return PortOpen(SshPort); }, 8000));

            // 主机指纹写到临时文件，不碰真实的 ~/.ssh/known_hosts
            string kh = Path.Combine(dir, "known_hosts");
            string me = Environment.UserName.ToLowerInvariant();
            string opts = "-o BatchMode=yes -o IdentitiesOnly=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=\"" + kh + "\" -o ConnectTimeout=5 -p " + SshPort + " ";
            Cmd.Result good = Cmd.Run(ssh, opts + "-i \"" + allowed + "\" \"" + Environment.UserName + "@127.0.0.1\" whoami", 20000, Cmd.Utf8);
            T.Check("已保存的公钥能登录（管理员走鹊桥写的公钥文件）", good.Ok && good.Output.ToLowerInvariant().Contains(me), good.Output);
            Cmd.Result bad = Cmd.Run(ssh, opts + "-i \"" + denied + "\" \"" + Environment.UserName + "@127.0.0.1\" whoami", 20000, Cmd.Utf8);
            T.Check("未保存的公钥被拒绝", !bad.Ok && bad.Output.Contains("Permission denied"), bad.Output);
            StopServer();
        }

        // ---------- 界面 ----------

        private static Button FindButton(Control parent, string text)
        {
            foreach (Control c in parent.Controls)
            {
                Button b = c as Button;
                if (b != null && b.Text == text) return b;
                b = FindButton(c, text);
                if (b != null) return b;
            }
            return null;
        }

        private static Label FindLabel(Control parent, string fragment)
        {
            foreach (Control c in parent.Controls)
            {
                Label l = c as Label;
                if (l != null && l.Text.Contains(fragment)) return l;
                l = FindLabel(c, fragment);
                if (l != null) return l;
            }
            return null;
        }

        // 容器里的直接子控件都排在了容器范围内
        private static string Overflow(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (!c.Visible) continue;
                if (c.Right > parent.Width + 1 || c.Bottom > parent.Height + 1)
                    return c.GetType().Name + " " + c.Right + "x" + c.Bottom + " > " + parent.Width + "x" + parent.Height;
            }
            return null;
        }

        private static void Ui(float dpi, string png)
        {
            float k = 96f / dpi;               // 期望的缩放倍数
            Theme.SetFactor(k);
            MainForm f = null;
            try
            {
                f = new MainForm();
                using (Bitmap bmp = T.Shot(f))
                {
                    Directory.CreateDirectory(ShotDir);
                    bmp.Save(Path.Combine(ShotDir, png), System.Drawing.Imaging.ImageFormat.Png);
                }
                ((NotifyIcon)T.Get(f, "tray")).Visible = false;
                T.Check("窗口尺寸按比例缩放（客户区）", Near(f.ClientSize.Width, 1216 * k) && Near(f.ClientSize.Height, 636 * k), f.ClientSize.Width + "x" + f.ClientSize.Height);
                T.Check("可滚动范围随缩放（恒等于设计最小尺寸，不随客户区变）", Near(f.AutoScrollMinSize.Width, 976 * k) && Near(f.AutoScrollMinSize.Height, 616 * k),
                    f.AutoScrollMinSize.Width + "x" + f.AutoScrollMinSize.Height);
                T.Check("没有多余滚动条", !f.HorizontalScroll.Visible && !f.VerticalScroll.Visible);
                T.Check("字体按比例缩放", Math.Abs(((Button)T.Get(f, "btnInstall")).Font.Size - 9.5f * k) < 0.3f);

                string bad = null;
                string pageName = "";
                T.Check("B 端有三个页面", f.PageCount == 3, f.PageCount.ToString());
                for (int i = 0; i < f.PageCount && bad == null; i++)
                {
                    f.ShowPage(i);
                    Application.DoEvents();
                    Panel page = f.PageAt(i);
                    bad = Overflow(page);
                    pageName = "第 " + (i + 1) + " 页";
                    foreach (Control card in page.Controls)
                    {
                        if (bad != null) break;
                        if (!card.Visible) continue;
                        bad = Overflow(card);
                    }
                }
                T.Check((k > 1 ? "150%" : "100%") + "：每个页面的卡片和卡片里的控件都不越界", bad == null, pageName + " " + bad);

                T.Check("操作按钮齐全", FindButton(f, "安装 / 修复 OpenSSH") != null && FindButton(f, "重新应用配置") != null
                    && FindButton(f, "更新防火墙") != null && FindButton(f, "启动服务") != null && FindButton(f, "停止服务") != null
                    && FindButton(f, "刷新状态") != null && FindButton(f, "还原配置") != null && FindButton(f, "保存公钥") != null
                    && FindButton(f, "从文件导入公钥") != null && FindButton(f, "恢复自动获取") != null && FindButton(f, "应用 IP") != null);
                T.Check("提示里给出 A 端应填的用户名", FindLabel(f, QueqiaoB.MainForm.AccountHint) != null);
                T.Check("提示里给出 A 端应填的 B 地址与端口", FindLabel(f, "B 地址 10.10.10.1") != null && FindLabel(f, "端口 22") != null);

                // 配置保存失败要报出来（K3）：把 ini 的路径指到一个同名目录上
                string blocked = Path.Combine(T.Scratch("blocked"), "queqiao-b.ini");
                Directory.CreateDirectory(blocked);
                string realIni = BCfg.IniPath;
                BCfg.IniPath = blocked;
                string err = BCfg.Save();
                BCfg.IniPath = realIni;
                T.Check("配置写不进去时返回原因（不悄无声息）", err != null && err.Contains("配置保存失败"), err);
            }
            finally
            {
                Theme.SetFactor(1f);
                if (f != null) f.Close();
            }
        }
    }
}
