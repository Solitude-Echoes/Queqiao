using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Queqiao;

namespace QueqiaoA
{
    internal class Rule
    {
        public string Host;
        public string LocalIp;
        public int LocalPort;
        public int RemotePort;

        public Rule(string host, string lip, int lport, int rport)
        {
            Host = host; LocalIp = lip; LocalPort = lport; RemotePort = rport;
        }

        public bool IsDomain { get { return RuleTable.IsDomain(Host); } }
        public string Mapping { get { return LocalIp + " " + Host; } }
        public string Listener { get { return LocalIp + ":" + LocalPort; } }
    }

    // 规则的校验与规范化
    internal static class RuleTable
    {
        private static readonly Regex DomainRe = new Regex(@"^[a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?)*$", RegexOptions.Compiled);
        private static readonly Regex HostRe = new Regex(@"^[A-Za-z0-9]([A-Za-z0-9.\-]{0,251}[A-Za-z0-9])?$", RegexOptions.Compiled);

        internal static bool IsDomain(string host)
        {
            IPAddress ip;
            return !IPAddress.TryParse(host, out ip);
        }

        // 严格校验一条规则并规范化；不合法时抛出带中文说明的异常
        internal static Rule Parse(string host, string lip, string lp, string rp)
        {
            host = (host ?? "").Trim().ToLowerInvariant();
            lip = (lip ?? "").Trim();
            lp = (lp ?? "").Trim();
            rp = (rp ?? "").Trim();
            if (host.Length == 0) throw new Exception("「域名 / 远端主机」不能为空（不需要的行请删掉）。");

            IPAddress v4;
            if (IPAddress.TryParse(host, out v4))
            {
                if (v4.AddressFamily != AddressFamily.InterNetwork) throw new Exception("远端主机只支持域名或 IPv4 地址：" + host);
                host = v4.ToString();
            }
            else if (!DomainRe.IsMatch(host))
            {
                throw new Exception("域名格式无效：" + host);
            }

            IPAddress local;
            if (!IPAddress.TryParse(lip, out local) || !Net.IsIpv4Loopback(local))
                throw new Exception("本地回环 IP 必须是 127.x.x.x（不能是内网地址）：" + lip);
            int l, r;
            if (!int.TryParse(lp, out l) || l < 1 || l > 65535) throw new Exception("本地端口无效：" + lp);
            if (!int.TryParse(rp, out r) || r < 1 || r > 65535) throw new Exception("远端端口无效：" + rp);
            if (IsDomain(host) && l != r)
                throw new Exception("域名规则的本地端口必须等于远端端口（客户端始终连接「域名:远端端口」）。");
            return new Rule(host, local.ToString(), l, r);
        }

        internal static void ValidateAll(List<Rule> rules)
        {
            if (rules.Count == 0) throw new Exception("至少需要一条流量规则。");
            Dictionary<string, bool> listener = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, bool> domain = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (Rule r in rules)
            {
                if (listener.ContainsKey(r.Listener))
                    throw new Exception("本地监听重复：" + r.Listener + "。同一回环 IP 的同一端口只能给一个目标用。");
                listener[r.Listener] = true;
                if (r.IsDomain)
                {
                    if (domain.ContainsKey(r.Host)) throw new Exception("域名重复：" + r.Host);
                    domain[r.Host] = true;
                }
            }
        }

        internal static void ValidateEndpoint(string server, int port, string user)
        {
            ValidateServerPort(server, port);
            if ((user ?? "").Trim().Length == 0) throw new Exception("「用户」不能为空：填 B 机上的管理员账户名。");
            if (user.IndexOf('"') >= 0 || user.IndexOf('@') >= 0) throw new Exception("「用户」不能包含 \" 或 @。");
        }

        internal static void ValidateServerPort(string server, int port)
        {
            if (!HostRe.IsMatch(server ?? "")) throw new Exception("B 地址格式无效：" + server);
            if (port < 1 || port > 65535) throw new Exception("端口无效（1-65535）。");
        }

        // 密钥路径会原样进 ssh / ssh-keygen 的命令行，不能带引号
        internal static void ValidateKeyPath(string key)
        {
            if ((key ?? "").Trim().Length == 0) throw new Exception("「密钥」不能为空：请填写私钥文件的路径。");
            if (key.IndexOf('"') >= 0) throw new Exception("「密钥」路径不能包含双引号。");
        }
    }

    // hosts 文件的纯文本变换：鹊桥管理的映射写成一个带标记的块，便于整体同步和整体移除
    internal static class HostsFile
    {
        internal const string Begin = "# >>> Queqiao (auto managed, do not edit) >>>";
        internal const string End = "# <<< Queqiao <<<";

        // 把规则对应的映射作为一整块写进 hosts（已有的管理块先摘除再重写）。没有变化时返回 null。
        internal static string Sync(string content, List<Rule> rules)
        {
            if (!HasDomain(rules)) return null;
            List<string> kept = Filter(Split(content), rules);
            TrimTrailingBlank(kept);
            kept.Add("");
            kept.Add(Begin);
            foreach (Rule r in rules) if (r.IsDomain) kept.Add(r.Mapping);
            kept.Add(End);
            string result = Join(kept, content);
            return result == content ? null : result;
        }

        // 删除管理块，以及旧版本留下的、与当前规则相同的映射行。没有变化时返回 null。
        internal static string Remove(string content, List<Rule> rules)
        {
            List<string> kept = Filter(Split(content), rules);
            TrimTrailingBlank(kept);
            string result = kept.Count == 0 ? "" : Join(kept, content);
            return result == content ? null : result;
        }

        internal static bool HasMapping(string content, string mapping)
        {
            foreach (string raw in content.Split('\n'))
                if (raw.Trim().TrimEnd('\r').Equals(mapping, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // hosts 里由"别人"写入的、把鹊桥管理的域名指向其它地址的行（会和鹊桥的映射打架）
        internal static List<string> FindForeignMappings(string content, List<Rule> rules)
        {
            List<string> found = new List<string>();
            Dictionary<string, Rule> byHost = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase);
            foreach (Rule r in rules) if (r.IsDomain) byHost[r.Host] = r;
            if (byHost.Count == 0) return found;

            string[] lines = content.Split('\n');
            bool inBlock = false;
            int budget = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                string t = line.Trim();
                if (inBlock)
                {
                    if (t.Equals(End, StringComparison.OrdinalIgnoreCase)) { inBlock = false; continue; }
                    // 结束标记丢了：跳过管理块残余的行数与 Filter 保持一致，之后继续检查，不能把后面的行全部漏掉
                    if (budget > 0 && IsManagedLine(t)) { budget--; continue; }
                    inBlock = false;
                }
                if (t.Equals(Begin, StringComparison.OrdinalIgnoreCase)) { inBlock = true; budget = byHost.Count; continue; }
                if (t.Length == 0 || t.StartsWith("#")) continue;
                string[] parts = t.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                for (int j = 1; j < parts.Length; j++)
                {
                    string name = parts[j];
                    int hash = name.IndexOf('#');
                    if (hash >= 0) name = name.Substring(0, hash);
                    if (name.Length == 0) break;
                    Rule r;
                    if (byHost.TryGetValue(name, out r) && !parts[0].Equals(r.LocalIp, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add("第 " + (i + 1) + " 行: " + line);
                        break;
                    }
                }
            }
            return found;
        }

        private static bool HasDomain(List<Rule> rules)
        {
            foreach (Rule r in rules) if (r.IsDomain) return true;
            return false;
        }

        private static List<string> Split(string content)
        {
            List<string> lines = new List<string>();
            foreach (string raw in content.Split('\n')) lines.Add(raw.TrimEnd('\r'));
            return lines;
        }

        private static string Join(List<string> lines, string original)
        {
            string nl = original.Contains("\r\n") ? "\r\n" : "\n";
            StringBuilder sb = new StringBuilder();
            foreach (string l in lines) { sb.Append(l); sb.Append(nl); }
            return sb.ToString();
        }

        private static void TrimTrailingBlank(List<string> lines)
        {
            while (lines.Count > 0 && lines[lines.Count - 1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        }

        // 摘掉管理块；与当前规则完全相同的旧映射行也一并摘掉（稍后会写进管理块）
        private static List<string> Filter(List<string> lines, List<Rule> rules)
        {
            HashSet<string> mine = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Rule r in rules) if (r.IsDomain) mine.Add(r.Mapping);
            List<string> kept = new List<string>();
            bool inBlock = false;
            int budget = 0;
            foreach (string line in lines)
            {
                string t = line.Trim();
                if (inBlock)
                {
                    if (t.Equals(End, StringComparison.OrdinalIgnoreCase)) { inBlock = false; continue; }
                    // 结束标记丢了：最多只跳过管理块里实际有的行数（块里只有域名映射），宁可多留别人的行
                    if (budget > 0 && IsManagedLine(t)) { budget--; continue; }
                    inBlock = false;
                }
                if (t.Equals(Begin, StringComparison.OrdinalIgnoreCase)) { inBlock = true; budget = mine.Count; continue; }
                if (mine.Contains(t)) continue;
                kept.Add(line);
            }
            return kept;
        }

        // 管理块里的行只能是"回环 IP + 域名"
        private static readonly Regex ManagedLineRe = new Regex(@"^127(\.\d{1,3}){3}\s+\S+$", RegexOptions.Compiled);

        private static bool IsManagedLine(string t)
        {
            return t.Length == 0 || ManagedLineRe.IsMatch(t);
        }
    }

    internal static class AppCfg
    {
        internal static string BaseDir = Path.GetDirectoryName(Application.ExecutablePath);
        internal static string IniPath = Path.Combine(BaseDir, "queqiao-a.ini");
        internal static string Server = "10.10.10.1";
        internal static int Port = 22;
        internal static string User = "Administrator";
        internal static string KeyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh\\queqiao_link");
        internal static string NicAlias = "";
        internal static string LocalIp = "10.10.10.2";
        internal static int Prefix = 24;
        internal static string ZcodePath = @"D:\Zcode\ZCode.exe";
        // B 机主机指纹记录在程序目录，而不是用户目录：整个文件夹拷走即用，重置时也只动这一个文件
        internal static string KnownHostsPath = Path.Combine(BaseDir, "queqiao_known_hosts");
        // 停止隧道后保留 hosts 映射：这些域名继续指向本机回环，不会被放行到内网
        internal static bool KeepHosts = true;
        internal static List<Rule> Rules = new List<Rule>();

        internal static void Load()
        {
            Rules.Clear();
            if (!File.Exists(IniPath)) { AddDefaults(); return; }
            string[] lines;
            try { lines = File.ReadAllLines(IniPath, Encoding.UTF8); }
            catch { AddDefaults(); return; }
            string rulesRaw = "";
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                if (k == "server") Server = v;
                else if (k == "port") { int t; if (int.TryParse(v, out t)) Port = t; }
                else if (k == "user") User = v;
                else if (k == "key") KeyPath = v;
                else if (k == "nic") NicAlias = v;
                else if (k == "ip") LocalIp = v;
                else if (k == "prefix") { int t; if (int.TryParse(v, out t)) Prefix = t; }
                else if (k == "zcode") ZcodePath = v;
                else if (k == "keephosts") KeepHosts = !(v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase));
                else if (k == "rules") rulesRaw = v;
            }
            // 这里只做宽松读取，让旧配置里的行都能显示出来；严格校验放在启动隧道时
            if (rulesRaw.Length > 0)
            {
                foreach (string p in rulesRaw.Split(';'))
                {
                    if (p.Trim().Length == 0) continue;
                    string[] f = p.Split(',');
                    if (f.Length != 4) continue;
                    int lp, rp;
                    if (!int.TryParse(f[2], out lp) || !int.TryParse(f[3], out rp)) continue;
                    string h = f[0].Trim(), lip = f[1].Trim();
                    if (h.Length == 0 || lip.Length == 0) continue;
                    Rules.Add(new Rule(h, lip, lp, rp));
                }
            }
            if (Rules.Count == 0) AddDefaults();
        }

        internal static void AddDefaults()
        {
            Rules.Clear();
            Rules.Add(new Rule("api.deepseek.com", "127.0.0.2", 443, 443));
            Rules.Add(new Rule("zcode.z.ai", "127.0.0.3", 443, 443));
            Rules.Add(new Rule("cdn-zcode.z.ai", "127.0.0.4", 443, 443));
        }

        internal static void Save()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# Queqiao A config");
            sb.AppendLine("server=" + Server);
            sb.AppendLine("port=" + Port);
            sb.AppendLine("user=" + User);
            sb.AppendLine("key=" + KeyPath);
            sb.AppendLine("nic=" + NicAlias);
            sb.AppendLine("ip=" + LocalIp);
            sb.AppendLine("prefix=" + Prefix);
            sb.AppendLine("zcode=" + ZcodePath);
            sb.AppendLine("keephosts=" + (KeepHosts ? "1" : "0"));
            StringBuilder r = new StringBuilder();
            foreach (Rule x in Rules)
            {
                if (r.Length > 0) r.Append(";");
                r.Append(x.Host + "," + x.LocalIp + "," + x.LocalPort + "," + x.RemotePort);
            }
            sb.AppendLine("rules=" + r.ToString());
            try { File.WriteAllText(IniPath, sb.ToString(), new UTF8Encoding(false)); } catch { }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            bool created;
            // Global\ 前缀：整机只允许一个实例（不限登录会话），两个实例会争抢 hosts 和同一个本地端口
            using (Mutex m = NewMutex(out created))
            {
                if (!created)
                {
                    MessageBox.Show("鹊桥 A 已经在运行，请查看任务栏托盘。", "鹊桥 A", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
            try { return new Mutex(true, "Global\\QueqiaoA_SingleInstance", out created); }
            catch (UnauthorizedAccessException) { return new Mutex(true, "QueqiaoA_SingleInstance", out created); }
        }
    }

    // Job Object：把 ssh.exe 挂进"随本程序一起结束"的作业里，本程序无论怎么退出都不会留下孤儿 ssh.exe
    internal static class JobObject
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        internal static IntPtr Create()
        {
            IntPtr h = CreateJobObject(IntPtr.Zero, null);
            if (h == IntPtr.Zero) return IntPtr.Zero;
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))))
            {
                CloseHandle(h);
                return IntPtr.Zero;
            }
            return h;
        }

        internal static bool Assign(IntPtr job, Process p)
        {
            if (job == IntPtr.Zero) return false;
            try { return AssignProcessToJobObject(job, p.Handle); }
            catch { return false; }
        }

        internal static void Close(IntPtr job)
        {
            if (job != IntPtr.Zero) CloseHandle(job);
        }
    }
    internal class MainForm : DpiForm
    {
        private TextBox txtServer, txtPort, txtUser, txtKey, txtLocalIp, txtPrefix, txtZcodePath;
        private ComboBox cmbNic;
        private DataGridView grid;
        private TextBox txtLog;
        private Label lblStatus;
        private CheckBox chkKeepHosts;
        private Button btnStart, btnStop;
        private NotifyIcon tray;
        private System.Windows.Forms.Timer tmrWatch, tmrGuard;
        private AppLog log;

        // 隧道状态。sshProc 只在 tunnelLock 内读写。
        private readonly object tunnelLock = new object();
        private Process sshProc;
        private IntPtr job;
        private volatile bool tunnelOn;             // 隧道已建立并在运行
        private volatile bool stopRequested = true; // 启动前、停止/退出后为 true；后台线程在"生效"之前都要检查它
        private int reconnecting;                   // 0/1：同一时刻只允许一个重连线程
        private int guardBusy;                      // 0/1：同一时刻只允许一个 hosts 守护线程
        private int failures;                       // 连续重连失败次数，用于退避
        private DateTime nextRetry = DateTime.MinValue;
        private DateTime lastReconnectLog = DateTime.MinValue;
        private bool launchAfterStart, keyAclFixed, hostKeyMismatch, keyPermWarned, authWarned, exiting;
        // 上一次启动隧道时用的规则。守护、重连、停止都以它为准：隧道运行期间界面上的规则改了也不影响正在运行的隧道
        private volatile List<Rule> activeRules;

        // 启动的代号：每次启动、停止、退出都加 1。启动线程发现代号变了，说明已被更新的操作取代，只结束自己起的 ssh 然后退出
        private int startGen;
        private volatile bool starting;             // 启动进行中（界面线程读写）
        private volatile bool hostsUnsynced;        // 隧道在跑，但 hosts 映射没写进去：看门狗每 3 秒补写一次

        // hosts 的"读取 → 变换 → 写回"必须整段互斥，否则停止时的清理和启动时的写入会互相覆盖。
        // hostsEpoch 每逢启动、停止、清理都加 1：排队中的操作发现代号变了就直接放弃，以最新的一次为准。
        // hostsEncoding 只在 hostsLock 内使用：读的时候确定编码，写回时用同一种。
        private readonly object hostsLock = new object();
        private int hostsEpoch;
        private Encoding hostsEncoding = Cmd.Utf8;
        private DateTime lastHostsErrLog = DateTime.MinValue;
        private Dictionary<string, bool> warnedForeign = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        internal static string HostsPath = Path.Combine(Environment.SystemDirectory, "drivers\\etc\\hosts");

        public MainForm()
        {
            BuildUi();
            log = new AppLog(txtLog, Path.Combine(AppCfg.BaseDir, "queqiao-a.log"));
            AppCfg.Load();
            LoadCfgToUi();
            RefreshNics();
            RefreshGrid();
            UpdateStatus("已就绪", Color.DarkRed);
            Log("鹊桥 A 已启动。配置保存在程序目录 queqiao-a.ini。");
            if (!Net.IsAdmin()) Log("警告：当前不是管理员权限，写 hosts 和改网卡 IP 可能失败。");
            ReportHostsState();
        }

        private void BuildUi()
        {
            Text = "鹊桥 A - 内网 AI 中继（操作机）";
            Size = new Size(1000, 808);
            MinimumSize = Size;
            StartPosition = FormStartPosition.CenterScreen;

            GroupBox g1 = new GroupBox();
            g1.Text = "1. 出口机（B）与密钥";
            g1.SetBounds(12, 10, 960, 96);
            txtServer = Qq.TextBox(78, 24, 140);
            txtPort = Qq.TextBox(266, 24, 54);
            txtUser = Qq.TextBox(372, 24, 448);   // 「机器名\账户名」一般比较长，右边界对齐下方「测试连接」按钮
            txtKey = Qq.TextBox(78, 56, 420);
            g1.Controls.Add(Qq.Label("B 地址", 16, 26, 60, 20));
            g1.Controls.Add(txtServer);
            g1.Controls.Add(Qq.Label("端口", 228, 26, 36, 20));
            g1.Controls.Add(txtPort);
            g1.Controls.Add(Qq.Label("用户", 334, 26, 36, 20));
            g1.Controls.Add(txtUser);
            g1.Controls.Add(Qq.Label("密钥", 16, 58, 60, 20));
            g1.Controls.Add(txtKey);
            g1.Controls.Add(Qq.Button("…", 504, 55, 26, 24, delegate(object s, EventArgs e)
            {
                SaveFileDialog d = new SaveFileDialog();
                d.Filter = "私钥文件|*.*";
                d.FileName = txtKey.Text;
                if (d.ShowDialog(this) == DialogResult.OK) txtKey.Text = d.FileName;
            }));
            g1.Controls.Add(Qq.Button("生成密钥", 538, 54, 90, 28, delegate(object s, EventArgs e) { OnGenKey(); }));
            g1.Controls.Add(Qq.Button("查看公钥", 634, 54, 90, 28, delegate(object s, EventArgs e) { OnShowPub(); }));
            g1.Controls.Add(Qq.Button("测试连接", 730, 54, 90, 28, delegate(object s, EventArgs e) { OnTestSsh(); }));

            GroupBox g2 = new GroupBox();
            g2.Text = "2. 本机 USB 私有网卡";
            g2.SetBounds(12, 114, 960, 78);
            cmbNic = new ComboBox();
            cmbNic.SetBounds(58, 28, 470, 24);
            cmbNic.DropDownStyle = ComboBoxStyle.DropDownList;
            txtLocalIp = Qq.TextBox(644, 28, 110);
            txtPrefix = Qq.TextBox(798, 28, 40);
            g2.Controls.Add(Qq.Label("网卡", 16, 30, 40, 20));
            g2.Controls.Add(cmbNic);
            g2.Controls.Add(Qq.Button("刷新", 534, 26, 70, 28, delegate(object s, EventArgs e) { RefreshNics(); }));
            g2.Controls.Add(Qq.Label("IP", 620, 30, 24, 20));
            g2.Controls.Add(txtLocalIp);
            g2.Controls.Add(Qq.Label("前缀", 762, 30, 36, 20));
            g2.Controls.Add(txtPrefix);
            g2.Controls.Add(Qq.Button("应用 IP", 848, 26, 96, 28, delegate(object s, EventArgs e) { ApplyNicIp(); }));

            GroupBox g3 = new GroupBox();
            g3.Text = "3. 流量规则（域名 → 本地回环 IP → 远端端口）";
            g3.SetBounds(12, 200, 960, 300);
            grid = new DataGridView();
            grid.SetBounds(12, 24, 936, 232);
            grid.AllowUserToAddRows = true;
            grid.AllowUserToDeleteRows = true;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.RowHeadersWidth = 28;
            grid.BackgroundColor = SystemColors.Window;   // 行没填满时默认是一块灰色，改成白色更干净
            grid.Columns.Add("host", "域名 / 远端主机");
            grid.Columns.Add("lip", "本地回环 IP");
            grid.Columns.Add("lport", "本地端口");
            grid.Columns.Add("rport", "远端端口");
            grid.Columns["host"].FillWeight = 46;
            grid.Columns["lip"].FillWeight = 22;
            grid.Columns["lport"].FillWeight = 16;
            grid.Columns["rport"].FillWeight = 16;
            // 域名靠 hosts 生效，客户端连的是「域名:远端端口」，所以本地端口必须跟着远端端口走
            grid.CellEndEdit += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.ColumnIndex != 3 && e.ColumnIndex != 0) return;
                DataGridViewRow row = grid.Rows[e.RowIndex];
                string host = Convert.ToString(row.Cells[0].Value).Trim();
                if (host.Length == 0 || !RuleTable.IsDomain(host)) return;
                row.Cells[2].Value = Convert.ToString(row.Cells[3].Value);
            };
            g3.Controls.Add(grid);
            g3.Controls.Add(Qq.Button("添加一行", 12, 262, 100, 28, delegate(object s, EventArgs e) { grid.Rows.Add("", "127.0.0.9", "443", "443"); }));
            g3.Controls.Add(Qq.Button("删除选中", 118, 262, 100, 28, delegate(object s, EventArgs e)
            {
                List<DataGridViewRow> sel = new List<DataGridViewRow>();
                foreach (DataGridViewRow r in grid.SelectedRows) sel.Add(r);
                foreach (DataGridViewRow r in sel)
                    if (!r.IsNewRow && grid.Rows.Contains(r)) grid.Rows.Remove(r);
            }));
            Label lhint = Qq.Label("每行生成一条 SSH 转发，并把域名写入 hosts 指向本地回环 IP。回环 IP 必须是 127.x.x.x，同一 IP 的同一端口不能重复。", 230, 266, 720, 20);
            lhint.ForeColor = Color.DimGray;
            g3.Controls.Add(lhint);

            AnchorStyles bottom = AnchorStyles.Bottom | AnchorStyles.Left;
            btnStart = Qq.Button("启动鹊桥", 12, 512, 160, 44, delegate(object s, EventArgs e) { StartTunnel(); });
            btnStart.Font = new Font("Microsoft YaHei", 11F, FontStyle.Bold);
            btnStart.Anchor = bottom;
            btnStop = Qq.Button("停止", 180, 512, 90, 44, delegate(object s, EventArgs e) { StopTunnel(); });
            btnStop.Anchor = bottom;
            btnStop.Enabled = false;
            Button btnCheck = Qq.Button("自检", 278, 512, 90, 44, delegate(object s, EventArgs e) { SelfCheck(); });
            btnCheck.Anchor = bottom;
            Button btnZcode = Qq.Button("启动 ZCode", 376, 512, 120, 44, delegate(object s, EventArgs e) { OnLaunchZcode(); });
            btnZcode.Anchor = bottom;
            lblStatus = Qq.Label("已停止", 510, 522, 460, 24);
            lblStatus.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            lblStatus.Font = new Font("Microsoft YaHei", 10F, FontStyle.Bold);
            lblStatus.ForeColor = Color.DarkRed;

            chkKeepHosts = new CheckBox();
            chkKeepHosts.Text = "停止后保持 hosts 映射（保持封锁）";
            chkKeepHosts.SetBounds(12, 570, 300, 22);
            chkKeepHosts.Anchor = bottom;
            chkKeepHosts.CheckedChanged += delegate(object s, EventArgs e)
            {
                AppCfg.KeepHosts = chkKeepHosts.Checked;
                AppCfg.Save();
            };
            Button btnCleanHosts = Qq.Button("清理 hosts", 322, 562, 100, 34, delegate(object s, EventArgs e) { OnCleanHosts(); });
            btnCleanHosts.Anchor = bottom;
            Button btnResetHostKey = Qq.Button("重置主机指纹", 430, 562, 120, 34, delegate(object s, EventArgs e) { OnResetHostKey(); });
            btnResetHostKey.Anchor = bottom;
            Label lblZ = Qq.Label("ZCode", 566, 571, 44, 20);
            lblZ.Anchor = bottom;
            txtZcodePath = Qq.TextBox(614, 566, 326);
            txtZcodePath.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Button btnBrowseZcode = Qq.Button("…", 946, 565, 30, 24, delegate(object s, EventArgs e)
            {
                OpenFileDialog d = new OpenFileDialog();
                d.Filter = "程序|ZCode.exe|可执行文件|*.exe|所有文件|*.*";
                if (d.ShowDialog(this) == DialogResult.OK) txtZcodePath.Text = d.FileName;
            });
            btnBrowseZcode.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.ReadOnly = true;
            txtLog.BackColor = Color.White;
            txtLog.Font = new Font("Consolas", 9F);
            txtLog.SetBounds(12, 606, 960, 154);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            Controls.Add(g1);
            Controls.Add(g2);
            Controls.Add(g3);
            Controls.Add(btnStart);
            Controls.Add(btnStop);
            Controls.Add(btnCheck);
            Controls.Add(btnZcode);
            Controls.Add(lblStatus);
            Controls.Add(chkKeepHosts);
            Controls.Add(btnCleanHosts);
            Controls.Add(btnResetHostKey);
            Controls.Add(lblZ);
            Controls.Add(txtZcodePath);
            Controls.Add(btnBrowseZcode);
            Controls.Add(txtLog);

            tmrWatch = new System.Windows.Forms.Timer();
            tmrWatch.Interval = 3000;
            tmrWatch.Tick += delegate(object s, EventArgs e) { WatchTick(); };

            tmrGuard = new System.Windows.Forms.Timer();
            tmrGuard.Interval = 30000;
            tmrGuard.Tick += delegate(object s, EventArgs e) { GuardTick(); };

            tray = new NotifyIcon();
            tray.Icon = SystemIcons.Application;
            tray.Text = "鹊桥 A";
            tray.Visible = true;
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("显示窗口", null, delegate { ShowMe(); });
            menu.Items.Add("启动鹊桥", null, delegate { StartTunnel(); });
            menu.Items.Add("停止", null, delegate { StopTunnel(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitApp(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowMe(); };

            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (exiting) return;
                e.Cancel = true;
                Hide();
                tray.ShowBalloonTip(2000, "鹊桥 A", "已最小化到托盘，隧道继续运行。", ToolTipIcon.Info);
            };

            DesignScrollMin = new Size(984, 769);
            Qq.EnableDpiScaling(this);
            Shown += delegate(object s, EventArgs e) { Qq.ClampToScreen(this); };
        }

        private void ShowMe()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void ExitApp()
        {
            if (exiting) return;
            exiting = true;
            lock (tunnelLock)
            {
                stopRequested = true;
                tunnelOn = false;
                KillSshLocked();
            }
            Interlocked.Increment(ref startGen);     // 还在启动途中的那次作废
            starting = false;
            tmrWatch.Stop();
            tmrGuard.Stop();
            // 作业句柄一关，万一还有残留的 ssh.exe 会被系统立即结束
            JobObject.Close(job);
            job = IntPtr.Zero;
            if (chkKeepHosts != null && !chkKeepHosts.Checked)
            {
                // 退出时只试一次、不刷新 DNS 缓存：界面线程不能在这里久等；没清掉的话下次启动后还能点「清理 hosts」
                bool repaired;
                if (!UpdateHosts(activeRules ?? AppCfg.Rules, true, NewHostsIntent(), 1, false, out repaired))
                    Log("hosts 未能清理（可能被安全软件锁定），下次启动后可点「清理 hosts」。");
            }
            tray.Visible = false;
            Close();
            Application.Exit();
        }

        // 宣告"用户有了新的意图"（启动 / 停止 / 清理）：排队中的 hosts 写入全部作废，返回给新操作用的代号
        private int NewHostsIntent()
        {
            lock (hostsLock) { return ++hostsEpoch; }
        }

        private void Log(string msg)
        {
            log.Write(msg);
        }

        private void UpdateStatus(string s, Color c)
        {
            Ui(delegate { lblStatus.Text = s; lblStatus.ForeColor = c; });
        }

        private void SetRunningButtons(bool canStart)
        {
            btnStart.Enabled = canStart;
            btnStop.Enabled = !canStart;
        }

        // ---------- 配置 / 规则 / 网卡 ----------

        private void LoadCfgToUi()
        {
            txtServer.Text = AppCfg.Server;
            txtPort.Text = AppCfg.Port.ToString();
            txtUser.Text = AppCfg.User;
            txtKey.Text = AppCfg.KeyPath;
            txtLocalIp.Text = AppCfg.LocalIp;
            txtPrefix.Text = AppCfg.Prefix.ToString();
            txtZcodePath.Text = AppCfg.ZcodePath;
            chkKeepHosts.Checked = AppCfg.KeepHosts;
        }

        private class UiValues
        {
            public string Server, User, Key, Nic, Zcode;
            public int Port;
            public List<Rule> Rules;
        }

        // 读取并严格校验界面上的输入。任何一项不合法都抛出带中文说明的异常，且不改动任何配置
        private UiValues ReadUi()
        {
            UiValues v = new UiValues();
            v.Rules = GridToRules();
            v.Server = txtServer.Text.Trim();
            if (!int.TryParse(txtPort.Text.Trim(), out v.Port)) throw new Exception("端口必须是数字。");
            v.User = txtUser.Text.Trim();
            v.Key = txtKey.Text.Trim();
            v.Nic = cmbNic.SelectedItem == null ? AppCfg.NicAlias : ((NicItem)cmbNic.SelectedItem).Alias;
            v.Zcode = txtZcodePath.Text.Trim();
            RuleTable.ValidateEndpoint(v.Server, v.Port, v.User);
            RuleTable.ValidateKeyPath(v.Key);
            return v;
        }

        // 从界面读取配置：全部校验通过后才写回并保存，返回规范化后的规则
        private List<Rule> SaveCfgFromUi()
        {
            UiValues v = ReadUi();
            AppCfg.Server = v.Server;
            AppCfg.Port = v.Port;
            AppCfg.User = v.User;
            AppCfg.KeyPath = v.Key;
            string lip = txtLocalIp.Text.Trim();
            int prefix;
            if (lip.Length > 0 && int.TryParse(txtPrefix.Text.Trim(), out prefix) && prefix >= 1 && prefix <= 32)
            {
                AppCfg.LocalIp = lip;
                AppCfg.Prefix = prefix;
            }
            AppCfg.NicAlias = v.Nic;
            AppCfg.ZcodePath = v.Zcode;
            AppCfg.Rules = v.Rules;
            AppCfg.Save();
            return AppCfg.Rules;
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
                    if (AppCfg.NicAlias.Length > 0 && ni.Name == AppCfg.NicAlias) cmbNic.SelectedItem = item;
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

        private void RefreshGrid()
        {
            grid.Rows.Clear();
            foreach (Rule r in AppCfg.Rules)
                grid.Rows.Add(r.Host, r.LocalIp, r.LocalPort.ToString(), r.RemotePort.ToString());
        }

        private List<Rule> GridToRules()
        {
            List<Rule> list = new List<Rule>();
            int rowNo = 0;
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.IsNewRow) continue;
                rowNo++;
                string h = Convert.ToString(row.Cells[0].Value);
                string lip = Convert.ToString(row.Cells[1].Value);
                string lp = Convert.ToString(row.Cells[2].Value);
                string rp = Convert.ToString(row.Cells[3].Value);
                try
                {
                    list.Add(RuleTable.Parse(h, lip, lp, rp));
                }
                catch (Exception ex)
                {
                    throw new Exception("第 " + rowNo + " 行：" + ex.Message);
                }
            }
            RuleTable.ValidateAll(list);
            return list;
        }

        private void ApplyNicIp()
        {
            try
            {
                if (cmbNic.SelectedItem == null) { Msg.Warn("请先选择私有网卡。", "鹊桥 A"); return; }
                string alias = ((NicItem)cmbNic.SelectedItem).Alias;
                string ip = txtLocalIp.Text.Trim();
                int prefix;
                if (!int.TryParse(txtPrefix.Text.Trim(), out prefix) || prefix < 1 || prefix > 32)
                { Msg.Warn("前缀无效（1-32）。", "鹊桥 A"); return; }
                IPAddress parsed;
                if (!IPAddress.TryParse(ip, out parsed) || parsed.AddressFamily != AddressFamily.InterNetwork
                    || Net.IsIpv4Loopback(parsed) || parsed.ToString().StartsWith("0."))
                { Msg.Warn("IP 无效：请填写私有链路上的 IPv4 地址（不能是回环地址或 0.x.x.x）。", "鹊桥 A"); return; }
                ip = parsed.ToString();
                Cmd.Result r = Cmd.Run("netsh", string.Format("interface ipv4 set address name=\"{0}\" static {1} {2}", alias, ip, Net.PrefixToMask(prefix)), 20000);
                Log("设置网卡 " + alias + " -> " + ip + "/" + prefix + (r.Output.Length > 0 ? " " + r.Output : ""));
                if (!r.Ok) { Msg.Warn("设置失败：" + r.Output + "\r\n请检查网卡名和权限。", "鹊桥 A"); return; }
                AppCfg.NicAlias = alias; AppCfg.LocalIp = ip; AppCfg.Prefix = prefix; AppCfg.Save();
                txtLocalIp.Text = ip;
                Msg.Info("已设置。", "鹊桥 A");
            }
            catch (Exception ex) { Log("设置 IP 失败: " + ex.Message); }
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

        private void OnGenKey()
        {
            try
            {
                string key = txtKey.Text.Trim();
                RuleTable.ValidateKeyPath(key);
                // 只写了文件名时保存到程序目录
                if (Path.GetDirectoryName(key) == "")
                {
                    key = Path.Combine(AppCfg.BaseDir, key);
                    txtKey.Text = key;
                }
                string dir = Path.GetDirectoryName(key);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(key))
                {
                    if (!Msg.Confirm("密钥已存在，是否重新生成？旧的公钥将失效，B 端需要重新保存公钥。", "鹊桥 A")) return;
                    try { File.Delete(key); } catch { }
                    try { File.Delete(key + ".pub"); } catch { }
                }
                Cmd.Result r = Cmd.Run(NeedTool("ssh-keygen.exe"), string.Format("-t ed25519 -f \"{0}\" -N \"\" -q", key), 20000, Cmd.Utf8);
                if (!File.Exists(key + ".pub"))
                {
                    Log("生成密钥失败: " + r.Output);
                    Msg.Warn("生成密钥失败，请确认本机已安装 OpenSSH 客户端（Win10 1809 及以上自带）。\r\n" + r.Output, "鹊桥 A");
                    return;
                }
                // OpenSSH 要求私钥只有本用户/SYSTEM/管理员可读，放在权限较宽的目录里会被直接拒绝使用
                Cmd.Result acl = Qq.TightenKeyAcl(key, true);
                keyAclFixed = acl.Ok;
                Log("已生成密钥: " + key + (acl.Ok ? "" : "（收紧权限失败: " + acl.Output + "）"));
                AppCfg.KeyPath = key;
                AppCfg.Save();
                OnShowPub();
            }
            catch (Exception ex) { Log("生成密钥异常: " + ex.Message); Msg.Warn("生成密钥失败：" + ex.Message, "鹊桥 A"); }
        }

        private void OnShowPub()
        {
            try
            {
                string pub = txtKey.Text.Trim() + ".pub";
                if (!File.Exists(pub)) { Msg.Warn("还没有公钥，请先生成密钥。", "鹊桥 A"); return; }
                string text = File.ReadAllText(pub).Trim();
                Form f = new Form();
                f.Text = "公钥 - 复制后粘贴到 B 端程序";
                f.Size = new Size(720, 220);
                f.StartPosition = FormStartPosition.CenterParent;
                f.MinimizeBox = false;
                Qq.EnableDpiScaling(f);
                Button b = Qq.Button("复制到剪贴板", 0, 0, 200, 40, delegate(object s, EventArgs e) { Clipboard.SetText(text); Msg.Info("已复制。", "鹊桥 A"); });
                b.Dock = DockStyle.Bottom;
                TextBox tb = new TextBox();
                tb.Multiline = true;
                tb.ReadOnly = true;
                tb.Dock = DockStyle.Fill;
                tb.Text = text;
                tb.SelectAll();
                f.Controls.Add(tb);
                f.Controls.Add(b);
                f.ShowDialog(this);
            }
            catch (Exception ex) { Log("读取公钥失败: " + ex.Message); }
        }

        private int ReadPort()
        {
            int port;
            int.TryParse(txtPort.Text.Trim(), out port);
            return port;
        }

        private void OnTestSsh()
        {
            try
            {
                string key = txtKey.Text.Trim();
                RuleTable.ValidateKeyPath(key);
                string server = txtServer.Text.Trim(), user = txtUser.Text.Trim();
                int port = ReadPort();
                RuleTable.ValidateEndpoint(server, port, user);
                if (!File.Exists(key)) { Msg.Warn("找不到私钥，请先生成。", "鹊桥 A"); return; }
                string args = string.Format("-o BatchMode=yes -o ConnectTimeout=6 -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=\"{0}\" -i \"{1}\" -p {2} \"{3}@{4}\" \"whoami\"",
                    AppCfg.KnownHostsPath, key, port, user, server);
                Cmd.Result r = Cmd.Run(NeedTool("ssh.exe"), args, 15000, Cmd.Utf8);
                Log("测试连接: " + r.Output);
                if (r.Ok) Msg.Info("连接成功，B 机返回：" + r.Output, "鹊桥 A");
                else Msg.Warn("连接失败：\r\n" + r.Output, "鹊桥 A");
            }
            catch (Exception ex) { Log("测试连接异常: " + ex.Message); Msg.Warn("测试连接失败：" + ex.Message, "鹊桥 A"); }
        }

        // B 重装/更换后主机指纹变化，ssh 会一直拒绝连接；这里删掉本机记录的旧指纹
        private void OnResetHostKey()
        {
            string server = txtServer.Text.Trim();
            int port = ReadPort();
            try { RuleTable.ValidateServerPort(server, port); }
            catch (Exception ex) { Msg.Warn(ex.Message, "鹊桥 A"); return; }
            string kh = AppCfg.KnownHostsPath;
            if (!File.Exists(kh))
            {
                Msg.Info("本机还没有记录过 B 机的主机指纹，无需重置。", "鹊桥 A");
                return;
            }
            if (!Msg.Confirm(
                "将删除本机记录的 B 机（" + server + "）主机指纹，下一次连接会重新信任它当前的指纹。\r\n"
                + "只在你确认 B 机重装或更换过时使用。\r\n\r\n确定重置吗？", "鹊桥 A")) return;
            string kg = NeedTool("ssh-keygen.exe");
            // 默认端口的记录不带端口后缀，非默认端口是 [地址]:端口
            Cmd.Result a = Cmd.Run(kg, "-R \"" + server + "\" -f \"" + kh + "\"", 15000, Cmd.Utf8);
            Cmd.Result b = port == 22 ? a : Cmd.Run(kg, "-R \"[" + server + "]:" + port + "\" -f \"" + kh + "\"", 15000, Cmd.Utf8);
            hostKeyMismatch = false;
            Log("已重置主机指纹。\r\n" + a.Output + (port == 22 ? "" : "\r\n" + b.Output));
            UpdateStatus("主机指纹已重置，可以重新启动鹊桥", Color.DarkOrange);
        }

        // ---------- 隧道 ----------

        private void StartTunnel()
        {
            if (tunnelOn) { Log("隧道已在运行。"); return; }
            if (starting) { Log("隧道正在启动，请稍候。"); return; }
            List<Rule> rules;
            try
            {
                rules = SaveCfgFromUi();
                if (!File.Exists(AppCfg.KeyPath))
                {
                    if (!Msg.Confirm("还没有密钥，是否立即生成？", "鹊桥 A")) return;
                    OnGenKey();
                    if (!File.Exists(AppCfg.KeyPath)) return;
                }
            }
            catch (Exception ex) { Msg.Warn(ex.Message, "鹊桥 A"); return; }

            starting = true;
            stopRequested = false;
            int epoch = NewHostsIntent();                  // 之前排队中的清理作废，以这次启动为准
            int gen = Interlocked.Increment(ref startGen);
            SetRunningButtons(false);
            UpdateStatus("正在启动隧道…", Color.DarkOrange);
            Log("正在启动隧道，共 " + rules.Count + " 条规则。");
            Thread t = new Thread(new ThreadStart(delegate { StartWorker(rules, gen, epoch); }));
            t.IsBackground = true;
            t.Start();
        }

        private void StartWorker(List<Rule> rules, int gen, int epoch)
        {
            Process mine = null;
            try
            {
                // 私钥所在目录权限过宽时 ssh 会拒绝使用它，启动前收紧一次（没成功的话下次启动再试）
                if (!keyAclFixed) keyAclFixed = Qq.TightenKeyAcl(AppCfg.KeyPath, true).Ok;

                lock (tunnelLock)
                {
                    // 启动前先确认端口是空的：已被占用多半是别的程序占着，直接给出明确提示
                    string occupied = FindOccupied(rules);
                    if (occupied != null)
                        throw new Exception("本地监听 " + occupied + " 已被其它程序占用。");
                    StartSshProcess(rules);
                    mine = sshProc;
                }

                bool ok = WaitListeners(rules, 8000);
                lock (tunnelLock)
                {
                    // 启动途中用户点了停止：只结束自己起的那个 ssh，不去碰别的启动的进程
                    if (gen != startGen || stopRequested)
                    {
                        if (object.ReferenceEquals(sshProc, mine)) KillSshLocked();
                        return;
                    }
                    if (!ok && object.ReferenceEquals(sshProc, mine)) KillSshLocked();
                }
                if (!ok)
                {
                    FailStart("本地监听未全部就绪，隧道启动失败。看上面 [ssh] 开头的日志找原因。");
                    return;
                }

                Log("隧道已建立，本地监听正常。正在写入 hosts…");
                bool synced = SyncHosts(rules, "启动", epoch);
                lock (tunnelLock)
                {
                    if (gen != startGen || stopRequested)
                    {
                        if (object.ReferenceEquals(sshProc, mine)) KillSshLocked();   // 写 hosts 期间用户点了停止
                        return;
                    }
                    tunnelOn = true;
                    activeRules = rules;
                }
                hostsUnsynced = !synced;
                failures = 0;
                nextRetry = DateTime.MinValue;
                hostKeyMismatch = keyPermWarned = authWarned = false;
                string pidText = "?";
                lock (tunnelLock) { if (sshProc != null) pidText = sshProc.Id.ToString(); }
                int ruleCount = rules.Count;
                Ui(delegate
                {
                    if (!tunnelOn) return;
                    tmrWatch.Start();
                    tmrGuard.Start();
                    if (hostsUnsynced) UpdateStatus("隧道运行中，但 hosts 写入失败：正在重试", Color.DarkOrange);
                    else UpdateStatus("运行中 · " + ruleCount + " 条规则 · 隧道 PID " + pidText, Color.Green);
                    tray.ShowBalloonTip(2000, "鹊桥 A", "隧道已启动。", ToolTipIcon.Info);
                });
                if (launchAfterStart)
                {
                    launchAfterStart = false;
                    Ui(LaunchZcodeNow);
                }
            }
            catch (Exception ex)
            {
                lock (tunnelLock)
                {
                    if (mine == null || object.ReferenceEquals(sshProc, mine)) KillSshLocked();
                }
                if (gen == startGen) FailStart("启动异常: " + ex.Message);
            }
            finally
            {
                // 只有"最新的这一次"启动才解除启动锁；被后来的启动/停止取代的那次不去碰它
                if (gen == startGen) starting = false;
            }
        }

        private void FailStart(string msg)
        {
            launchAfterStart = false;
            Log(msg);
            Ui(delegate { SetRunningButtons(true); UpdateStatus("启动失败", Color.DarkRed); });
        }

        // 调用方必须持有 tunnelLock
        private void StartSshProcess(List<Rule> rules)
        {
            KillSshLocked();     // 重连时把已经退出的旧进程对象收掉，免得句柄一直留着
            StringBuilder a = new StringBuilder();
            a.Append("-N -o ExitOnForwardFailure=yes -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=\"" + AppCfg.KnownHostsPath + "\" ");
            a.Append("-o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o ConnectTimeout=5 ");
            foreach (Rule r in rules)
                a.AppendFormat("-L {0}:{1}:{2}:{3} ", r.LocalIp, r.LocalPort, r.Host, r.RemotePort);
            a.AppendFormat("-i \"{0}\" -p {1} \"{2}@{3}\"", AppCfg.KeyPath, AppCfg.Port, AppCfg.User, AppCfg.Server);

            ProcessStartInfo psi = new ProcessStartInfo(NeedTool("ssh.exe"), a.ToString());
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = true;
            psi.StandardErrorEncoding = Cmd.Utf8;
            Process p = new Process();
            p.StartInfo = psi;
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data != null) OnSshLine(e.Data);
            };
            p.Start();
            p.StandardInput.Close();     // 不给 ssh 任何标准输入，免得它在后台等输入
            p.BeginErrorReadLine();
            if (job == IntPtr.Zero) job = JobObject.Create();
            if (!JobObject.Assign(job, p)) Log("警告：无法把 ssh 纳入作业对象，程序被强制结束时 ssh.exe 可能残留。");
            sshProc = p;
            Log("SSH 隧道进程已启动，PID " + p.Id);
        }

        // 调用方必须持有 tunnelLock
        private void KillSshLocked()
        {
            Process p = sshProc;
            sshProc = null;
            if (p == null) return;
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); } }
            catch { }
            try { p.Close(); } catch { }
        }

        private void OnSshLine(string line)
        {
            Log("[ssh] " + line);
            if (line.IndexOf("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (hostKeyMismatch) return;
                hostKeyMismatch = true;
                Log("B 机的主机指纹和之前记录的不一致（B 可能重装过）。确认是同一台 B 机后，点「重置主机指纹」再启动。");
                UpdateStatus("主机指纹已变化，请点「重置主机指纹」", Color.DarkRed);
            }
            else if (!keyPermWarned && (line.IndexOf("UNPROTECTED PRIVATE KEY FILE", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("too open", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                keyPermWarned = true;
                Log("私钥文件权限过宽，ssh 已拒绝使用它。请点「生成密钥」重新生成（会自动收紧权限）。");
            }
            else if (!authWarned && line.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                authWarned = true;
                Log("认证被拒绝：请确认 B 端已保存这台机器的公钥（「查看公钥」→ B 端「保存公钥」），且「用户」填的是 B 机上的管理员账户名。");
            }
        }

        private static bool Listening(string ip, int port)
        {
            try
            {
                foreach (IPEndPoint ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                    if (ep.Port == port && ep.Address.ToString() == ip) return true;
            }
            catch { }
            return false;
        }

        private static string FindOccupied(List<Rule> rules)
        {
            foreach (Rule r in rules)
                if (Listening(r.LocalIp, r.LocalPort)) return r.Listener;
            return null;
        }

        // 等所有本地监听就绪；只看监听端口，不去真正建连（建连会让 B 机向目标发起连接）
        private static bool WaitListeners(List<Rule> rules, int totalMs)
        {
            DateTime end = DateTime.Now.AddMilliseconds(totalMs);
            while (true)
            {
                if (AllListening(rules)) return true;
                if (DateTime.Now >= end) return false;
                Thread.Sleep(200);
            }
        }

        private static bool AllListening(List<Rule> rules)
        {
            foreach (Rule r in rules)
                if (!Listening(r.LocalIp, r.LocalPort)) return false;
            return true;
        }

        private static bool TestTcp(string ip, int port, int timeoutMs)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(ip, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    c.EndConnect(ar);
                    return true;
                }
            }
            catch { return false; }
        }

        // ---------- 看门狗：ssh 进程退出后自动重连 ----------

        private void WatchTick()
        {
            if (!tunnelOn || stopRequested) return;
            if (hostsUnsynced) GuardTick();     // hosts 映射没写进去：不等 30 秒的守护周期，先补写
            lock (tunnelLock) { if (sshProc != null && !sshProc.HasExited) return; }
            if (DateTime.Now < nextRetry) return;
            if (Interlocked.CompareExchange(ref reconnecting, 1, 0) != 0) return;
            Thread t = new Thread(delegate()
            {
                try { ReconnectWorker(); }
                catch (Exception ex) { Log("重连异常: " + ex.Message); }
                finally { Interlocked.Exchange(ref reconnecting, 0); }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void ReconnectWorker()
        {
            List<Rule> rules = activeRules;      // 以启动时的规则为准
            if (rules == null) return;
            // B 机长时间不在线时每几秒就会试一次，提示日志限流到 30 秒一条
            bool quiet = (DateTime.Now - lastReconnectLog).TotalSeconds < 30;
            lastReconnectLog = DateTime.Now;
            if (!quiet) Log("隧道断开，正在重连…");
            UpdateStatus("隧道断开，重连中…", Color.DarkOrange);

            Process mine = null;
            lock (tunnelLock)
            {
                // 与「停止」互斥：要么这里先起 ssh（随后停止时会把它结束掉），要么停止先发生（这里直接放弃）
                if (stopRequested || !tunnelOn) return;
                string occupied = FindOccupied(rules);
                if (occupied != null)
                {
                    if (!quiet) Log("无法重连：本地监听 " + occupied + " 被其它程序占用。");
                    return;
                }
                StartSshProcess(rules);
                mine = sshProc;
            }

            bool ok = WaitListeners(rules, 8000);
            lock (tunnelLock)
            {
                if (stopRequested || !tunnelOn)
                {
                    if (object.ReferenceEquals(sshProc, mine)) KillSshLocked();   // 停止恰好发生在重连途中
                    return;
                }
                if (!ok && object.ReferenceEquals(sshProc, mine)) KillSshLocked();
            }
            if (ok)
            {
                failures = 0;
                nextRetry = DateTime.MinValue;
                hostKeyMismatch = keyPermWarned = authWarned = false;
                Log("隧道已重连。");
                UpdateStatus(hostsUnsynced ? "隧道运行中，但 hosts 写入失败：正在重试" : "运行中 · 隧道已重连",
                    hostsUnsynced ? Color.DarkOrange : Color.Green);
                return;
            }
            failures++;
            // 连不上时逐步放慢重试节奏：5 秒 → 15 秒 → 60 秒
            double delay = failures <= 3 ? 5 : failures <= 10 ? 15 : 60;
            nextRetry = DateTime.Now.AddSeconds(delay);
            UpdateStatus("重连失败，" + (int)delay + " 秒后重试", Color.DarkOrange);
        }

        private void StopTunnel()
        {
            bool wasRunning;
            List<Rule> rules = activeRules ?? AppCfg.Rules;
            lock (tunnelLock)
            {
                wasRunning = tunnelOn || sshProc != null;
                stopRequested = true;
                tunnelOn = false;
                KillSshLocked();
            }
            Interlocked.Increment(ref startGen);     // 还在启动途中的那次作废
            starting = false;
            int epoch = NewHostsIntent();             // 排队中的 hosts 写入作废，以这次停止为准
            tmrWatch.Stop();
            tmrGuard.Stop();
            hostsUnsynced = false;
            SetRunningButtons(true);
            if (!wasRunning) { UpdateStatus("已停止", Color.DarkRed); return; }
            activeRules = null;
            if (chkKeepHosts.Checked)
            {
                // 以 hosts 文件的实际内容为准，不凭规则数量下结论
                int total = 0, present = 0;
                lock (hostsLock)
                {
                    string content = ReadHosts();
                    foreach (Rule r in rules)
                        if (r.IsDomain) { total++; if (content != null && HostsFile.HasMapping(content, r.Mapping)) present++; }
                }
                string status = "已停止";
                if (total > 0 && present == total)
                {
                    Log("隧道已停止。hosts 里的 " + total + " 条映射已保留：这些域名继续指向本机回环，不会被放行到内网。");
                    status = "已停止 · hosts 映射保留";
                }
                else if (total > 0)
                {
                    Log("隧道已停止。注意：hosts 里有 " + (total - present) + " 条映射缺失（共 " + total + " 条），这些域名没有被封锁；可点「清理 hosts」后重新启动隧道。");
                    status = "已停止 · hosts 映射不完整";
                }
                else Log("隧道已停止。");
                UpdateStatus(status, Color.DarkRed);
                return;
            }
            Log("隧道已停止。正在清理 hosts…");
            UpdateStatus("已停止 · 正在清理 hosts", Color.DarkRed);
            Thread t = new Thread(new ThreadStart(delegate
            {
                bool ok = CleanHosts(rules, epoch);
                if (IsStale(epoch)) return;     // 清理途中隧道又启动了：状态由新的启动来更新
                UpdateStatus(ok ? "已停止" : "已停止 · hosts 清理失败", Color.DarkRed);
            }));
            t.IsBackground = true;
            t.Start();
        }

        private bool IsStale(int epoch)
        {
            lock (hostsLock) { return hostsEpoch != epoch; }
        }

        // 删除 hosts 里鹊桥的映射；被安全软件占用时最多重试 3 秒。
        // epoch 是调用方宣告意图时拿到的代号：清理途中又有新的启动，本次清理就作废
        private bool CleanHosts(List<Rule> rules, int epoch)
        {
            bool repaired;
            if (!UpdateHosts(rules, true, epoch, 15, true, out repaired))
            {
                if (IsStale(epoch)) Log("本次 hosts 清理已取消：隧道已重新启动。");
                else Log("清理 hosts 失败（可能被安全软件锁定），可稍后点「清理 hosts」重试。");
                return false;
            }
            Log("hosts 已清理。");
            return true;
        }

        private void OnCleanHosts()
        {
            string msg = "将从 hosts 中删除鹊桥写入的全部映射。之后这些域名不再被封锁：如果本机能直接上网，"
                + "ZCode 等程序的请求会改走本机的默认网络。";
            if (tunnelOn || starting) msg = "隧道正在运行，会先停止隧道。\r\n\r\n" + msg;
            if (!Msg.Confirm(msg + "\r\n\r\n确定清理吗？", "鹊桥 A")) return;
            if (tunnelOn || starting) StopTunnel();
            int epoch = NewHostsIntent();     // 停止时排队的清理（如果有）也以这一次为准
            Thread t = new Thread(new ThreadStart(delegate
            {
                bool ok = CleanHosts(AppCfg.Rules, epoch);
                if (IsStale(epoch)) return;
                UpdateStatus(ok ? "hosts 已清理" : "hosts 清理失败，可稍后重试", Color.DarkRed);
            }));
            t.IsBackground = true;
            t.Start();
        }

        // ---------- hosts 守护：安全软件可能改写 hosts，定期检查并补回 ----------

        private void GuardTick()
        {
            if (!tunnelOn || stopRequested) return;
            if (Interlocked.CompareExchange(ref guardBusy, 1, 0) != 0) return;
            List<Rule> rules = activeRules;
            if (rules == null) { Interlocked.Exchange(ref guardBusy, 0); return; }
            Thread t = new Thread(delegate()
            {
                try { GuardOnce(rules); }
                catch (Exception ex) { Log("hosts 守护异常: " + ex.Message); }
                finally { Interlocked.Exchange(ref guardBusy, 0); }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void GuardOnce(List<Rule> rules)
        {
            if (!tunnelOn || stopRequested) return;
            // 用"此刻"的代号：守护只在隧道运行期间工作，它的意图始终与当前状态一致；期间有人停止了，代号一变自然作废
            int epoch;
            lock (hostsLock) { epoch = hostsEpoch; }
            bool repaired;
            if (!UpdateHosts(rules, false, epoch, 15, true, out repaired))
            {
                // 映射缺失或被改，而且写不回去：看门狗每 3 秒补写一次，直到成功
                if (!hostsUnsynced) Log("警告：hosts 映射缺失或被修改，且写入失败（可能被安全软件锁定），将自动重试。");
                hostsUnsynced = true;
                UpdateStatus("隧道运行中，但 hosts 写入失败：正在重试", Color.DarkOrange);
                return;
            }
            if (hostsUnsynced)
            {
                hostsUnsynced = false;
                Log("hosts 映射已写入。");
                UpdateStatus("运行中 · hosts 映射已恢复", Color.Green);
            }
            else if (repaired) Log("检测到 hosts 映射缺失或被修改，已恢复。");
            string content;
            lock (hostsLock) { content = ReadHosts(); }
            if (content == null) return;
            foreach (string f in HostsFile.FindForeignMappings(content, rules))
            {
                // 去掉"第 N 行: "再比较：行号一变就会被当成新条目而重复提示
                string key = f.Substring(f.IndexOf(": ", StringComparison.Ordinal) + 2);
                if (warnedForeign.ContainsKey(key)) continue;
                warnedForeign[key] = true;
                Log("警告：hosts 里有一条不是鹊桥写的映射，可能让域名绕过隧道或连不上 —— " + f);
            }
        }

        // ---------- hosts 读写 ----------

        // 在锁内完成一次"读取 → 变换 → 写回"，被安全软件占用时重试（每次间隔 200 毫秒）。
        //   remove = false：把规则的映射同步进 hosts；remove = true：删除鹊桥的映射
        //   epoch   ：调用方宣告意图时拿到的代号；期间又有新的启动/停止/清理，本次操作直接作废
        // 返回 true 表示 hosts 已经是目标状态；repaired 表示这次确实改写了文件
        private bool UpdateHosts(List<Rule> rules, bool remove, int epoch, int attempts, bool flush, out bool repaired)
        {
            repaired = false;
            for (int i = 0; i < attempts; i++)
            {
                bool stale = false, done = false;
                lock (hostsLock)
                {
                    if (hostsEpoch != epoch) stale = true;
                    else
                    {
                        string content = ReadHosts();
                        if (content != null)
                        {
                            string next = remove ? HostsFile.Remove(content, rules) : HostsFile.Sync(content, rules);
                            if (next == null) done = true;
                            else if (TryWriteHosts(next) == null) { done = true; repaired = true; }
                        }
                    }
                }
                if (stale) return false;
                if (done)
                {
                    if (repaired && flush) FlushDns();
                    return true;
                }
                Thread.Sleep(200);
            }
            return false;
        }

        // 读取 hosts；被独占占用时返回 null。调用方必须持有 hostsLock
        private string ReadHosts()
        {
            try
            {
                byte[] data;
                using (FileStream fs = new FileStream(HostsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    data = new byte[fs.Length];
                    int off = 0;
                    while (off < data.Length)
                    {
                        int n = fs.Read(data, off, data.Length - off);
                        if (n <= 0) break;
                        off += n;
                    }
                }
                // 优先按 UTF-8 严格解码；文件里有其它编码的注释时退回系统代码页，写回时用同一种编码
                try { hostsEncoding = new UTF8Encoding(false, true); return hostsEncoding.GetString(data); }
                catch { hostsEncoding = Encoding.Default; return hostsEncoding.GetString(data); }
            }
            catch { return null; }
        }

        // 覆盖 hosts 一次；先写后截断，任何时刻文件都不会是空的。返回失败原因或 null。调用方必须持有 hostsLock
        private string TryWriteHosts(string text)
        {
            try
            {
                FileAttributes attr = File.GetAttributes(HostsPath);
                bool wasReadOnly = (attr & FileAttributes.ReadOnly) != 0;
                if (wasReadOnly) File.SetAttributes(HostsPath, attr & ~FileAttributes.ReadOnly);
                try
                {
                    byte[] data = hostsEncoding.GetBytes(text);
                    // 写入期间只允许别人读（FileShare.Read）：有别的程序正在写时这里会打开失败，由调用方重试
                    using (FileStream fs = new FileStream(HostsPath, FileMode.Open, FileAccess.Write, FileShare.Read))
                    {
                        fs.Write(data, 0, data.Length);
                        fs.SetLength(data.Length);
                        fs.Flush(true);
                    }
                }
                finally
                {
                    if (wasReadOnly) File.SetAttributes(HostsPath, File.GetAttributes(HostsPath) | FileAttributes.ReadOnly);
                }
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        // 把规则的映射同步进 hosts。返回 false 表示没写进去（被安全软件占用），或者已被更新的启动/停止取代
        private bool SyncHosts(List<Rule> rules, string why, int epoch)
        {
            bool repaired;
            if (UpdateHosts(rules, false, epoch, 15, true, out repaired)) return true;
            // 长时间被安全软件锁定时每几秒就会失败一次，失败原因限流到 30 秒记一条
            if ((DateTime.Now - lastHostsErrLog).TotalSeconds >= 30)
            {
                lastHostsErrLog = DateTime.Now;
                Log(why + "：hosts 读取或写入失败（可能被安全软件占用）。");
            }
            return false;
        }

        private static void FlushDns()
        {
            Cmd.Run("ipconfig", "/flushdns", 10000);
        }

        // 启动时提示 hosts 里是否还留着上次保留的映射（这些域名在隧道启动前处于封锁状态）
        private void ReportHostsState()
        {
            string content;
            lock (hostsLock) { content = ReadHosts(); }
            if (content == null) return;
            int n = 0;
            foreach (Rule r in AppCfg.Rules)
                if (r.IsDomain && HostsFile.HasMapping(content, r.Mapping)) n++;
            if (n > 0)
                Log("hosts 中有 " + n + " 条鹊桥映射：这些域名当前被指向本机回环，启动隧道后恢复可用，点「清理 hosts」可移除。");
        }

        // ---------- 自检 / ZCode ----------

        private void SelfCheck()
        {
            UiValues v;
            // 只读不存：隧道运行期间，正在生效的规则不能被自检改动
            try { v = ReadUi(); }
            catch (Exception ex) { Msg.Warn(ex.Message, "鹊桥 A"); return; }
            List<Rule> rules = v.Rules;
            Thread t = new Thread(delegate()
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("[自检 " + DateTime.Now.ToString("HH:mm:ss") + "]");
                sb.AppendLine("B 机 " + v.Server + ":" + v.Port + " -> "
                    + (TestTcp(v.Server, v.Port, 2000) ? "可达" : "不可达（查网线、两端 IP、B 端服务与防火墙）"));
                string hosts;
                lock (hostsLock) { hosts = ReadHosts(); }
                foreach (Rule r in rules)
                {
                    string line = r.Host + " -> " + r.Listener + "  监听: " + (Listening(r.LocalIp, r.LocalPort) ? "正常" : "不通");
                    if (r.IsDomain)
                    {
                        string h = hosts == null ? "读取失败" : HostsFile.HasMapping(hosts, r.Mapping) ? "正确" : "缺失";
                        string dns = "-";
                        try
                        {
                            string ips = "";
                            foreach (IPAddress ip in Dns.GetHostAddresses(r.Host)) ips += (ips.Length > 0 ? "," : "") + ip;
                            dns = ips.Length == 0 ? "无解析" : (ips == r.LocalIp ? "一致" : "不一致(" + ips + ")");
                        }
                        catch { dns = "解析失败"; }
                        line += "  hosts: " + h + "  解析: " + dns;
                    }
                    sb.AppendLine(line);
                }
                string report = sb.ToString().TrimEnd();
                Log(report);
                Ui(delegate { Msg.Info(report, "自检结果"); });   // 弹窗必须在界面线程上
            });
            t.IsBackground = true;
            t.Start();
        }

        private void OnLaunchZcode()
        {
            string p = txtZcodePath.Text.Trim();
            if (!File.Exists(p)) { Msg.Warn("找不到 ZCode: " + p + "\r\n请点右侧「…」选择 ZCode.exe。", "鹊桥 A"); return; }
            AppCfg.ZcodePath = p;
            AppCfg.Save();
            if (tunnelOn) { LaunchZcodeNow(); return; }
            if (!Msg.Confirm("鹊桥隧道还没运行，此时启动的 ZCode 连不上 AI。\r\n是否先启动鹊桥，隧道就绪后再打开 ZCode？", "鹊桥 A")) return;
            launchAfterStart = true;
            StartTunnel();
        }

        private void LaunchZcodeNow()
        {
            try
            {
                string p = AppCfg.ZcodePath;
                if (!File.Exists(p)) { Msg.Warn("找不到 ZCode: " + p, "鹊桥 A"); return; }
                Process.Start(p);
                Log("已启动 ZCode: " + p);
            }
            catch (Exception ex) { Log("启动 ZCode 失败: " + ex.Message); }
        }
    }
}
