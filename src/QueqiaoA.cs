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
        public string Note = "";      // 说明文字（内置规则带厂商名；用户自己加的可以为空）。不写进 ini，读回来时按主机名重新查

        public Rule(string host, string lip, int lport, int rport)
        {
            Host = host; LocalIp = lip; LocalPort = lport; RemotePort = rport;
        }

        public bool IsDomain { get { return RuleTable.IsDomain(Host); } }
        public string Mapping { get { return LocalIp + " " + Host; } }
        public string Listener { get { return LocalIp + ":" + LocalPort; } }
    }

    // 内置的常用 AI 服务规则。新装的程序默认带着它们；从旧版本升级上来时，缺的会自动补上（只加不删，而且只做一次）。
    // 这里的主机名都查过各家的官方文档；加新的条目时把 DefaultsVersion 加 1，老用户的配置才会补上它
    internal static class BuiltinRules
    {
        private class Entry
        {
            public string Host, Note;
            public Entry(string host, string note) { Host = host; Note = note; }
        }

        private static readonly Entry[] Items =
        {
            new Entry("api.deepseek.com", "DeepSeek 开放平台"),
            new Entry("zcode.z.ai", "ZCode"),
            new Entry("cdn-zcode.z.ai", "ZCode 静态资源"),
            new Entry("chat.deepseek.com", "DeepSeek 网页版"),
            new Entry("open.bigmodel.cn", "智谱 GLM 开放平台 / GLM Coding Plan（国内）"),
            new Entry("api.z.ai", "Z.ai GLM Coding Plan（海外）"),
            new Entry("api.kimi.com", "Kimi Code"),
            new Entry("api.moonshot.cn", "Moonshot 开放平台（国内）"),
            new Entry("api.moonshot.ai", "Moonshot 开放平台（海外）"),
            new Entry("dashscope.aliyuncs.com", "阿里云百炼 / 通义千问"),
            new Entry("coding.dashscope.aliyuncs.com", "通义 Coding Plan（国内）"),
            new Entry("dashscope-intl.aliyuncs.com", "阿里云百炼（国际）"),
            new Entry("api.anthropic.com", "Claude API / Claude Code"),
            new Entry("claude.ai", "Claude 网页版与登录"),
            new Entry("statsig.anthropic.com", "Claude Code 启动时检查功能开关"),
            new Entry("api.openai.com", "OpenAI API"),
            new Entry("chatgpt.com", "ChatGPT / Codex"),
            new Entry("generativelanguage.googleapis.com", "Gemini API"),
            new Entry("cloudcode-pa.googleapis.com", "Gemini CLI"),
            new Entry("aistudio.google.com", "Google AI Studio"),
            new Entry("ark.cn-beijing.volces.com", "火山方舟（豆包）"),
            new Entry("api.siliconflow.cn", "硅基流动"),
            new Entry("openrouter.ai", "OpenRouter"),
            new Entry("api.x.ai", "xAI Grok"),
        };

        // 内置规则固定用 127.0.0.2 起的回环地址；合并进旧配置时若已被占用，从这里往后找空位
        private const int FirstOctet = 2;

        internal static int Count { get { return Items.Length; } }

        internal static string NoteOf(string host)
        {
            foreach (Entry e in Items) if (string.Equals(e.Host, host, StringComparison.OrdinalIgnoreCase)) return e.Note;
            return "";
        }

        private static string IpAtIndex(int index) { return "127.0.0." + (FirstOctet + index); }

        // 全部内置规则（新装时的默认规则表）
        internal static List<Rule> Defaults()
        {
            List<Rule> list = new List<Rule>();
            for (int i = 0; i < Items.Length; i++) list.Add(new Rule(Items[i].Host, IpAtIndex(i), 443, 443) { Note = Items[i].Note });
            return list;
        }

        // 把配置里还没有的内置规则补进去。返回补上的条数
        internal static int MergeInto(List<Rule> rules)
        {
            HashSet<string> hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Rule r in rules) { hosts.Add(r.Host); ips.Add(r.LocalIp); }
            int added = 0, next = FirstOctet + Items.Length;
            for (int i = 0; i < Items.Length; i++)
            {
                if (hosts.Contains(Items[i].Host)) continue;
                string ip = IpAtIndex(i);
                if (ips.Contains(ip))
                {
                    while (ips.Contains("127.0.0." + next) && next < 255) next++;
                    if (next >= 255) break;                     // 回环地址用完了
                    ip = "127.0.0." + next;
                }
                hosts.Add(Items[i].Host);
                ips.Add(ip);
                rules.Add(new Rule(Items[i].Host, ip, 443, 443) { Note = Items[i].Note });
                added++;
            }
            return added;
        }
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

        // SOCKS 端口不能和任何规则的本地监听撞车（ssh -D 绑定的是 127.0.0.1:端口）
        internal static void ValidateSocksPort(int port, List<Rule> rules)
        {
            if (port < 1 || port > 65535) throw new Exception("SOCKS 端口无效（1-65535）。");
            if (rules != null)
                foreach (Rule r in rules)
                    if (r.LocalIp == "127.0.0.1" && r.LocalPort == port)
                        throw new Exception("SOCKS 端口 " + port + " 与规则里的本地监听 127.0.0.1:" + port + " 冲突，请换一个端口。");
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

        // 私有链路地址：普通的 IPv4 单播地址，不能是回环或 0.x
        internal static string ValidateLinkIp(string ip, out int prefix, string prefixText, string what)
        {
            prefix = 0;
            IPAddress a;
            if (!IPAddress.TryParse((ip ?? "").Trim(), out a) || !Net.IsRoutableIpv4(ip))
                throw new Exception(what + "无效：请填写私有链路上的 IPv4 地址（不能是回环地址或 0.x.x.x）。");
            if (!int.TryParse(prefixText, out prefix) || prefix < 1 || prefix > 32) throw new Exception(what + "前缀无效（1-32）。");
            return a.ToString();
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
        internal static string BaseDir = AppInfo.Dir;
        internal static string IniPath = Path.Combine(BaseDir, "queqiao-a.ini");
        internal static string Server = "10.10.10.1";
        internal static int Port = 22;
        internal static string User = "Administrator";
        internal static string KeyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh\\queqiao_link");
        internal static string NicAlias = "";
        internal static string LocalIp = "10.10.10.2";
        internal static int Prefix = 24;
        // 启动隧道时自动把所选网卡配成上面的地址
        internal static bool AutoNic = true;
        // 内网网卡（外网隔离的范围）；留空则自动识别
        internal static string LanAlias = "";
        // 阻断经内网网卡直接访问公网（默认关闭）
        internal static bool Isolate = false;
        internal static string IsolateExcept = "";
        // SOCKS5 动态转发：供支持代理的程序直接使用；TUN 进程模式也靠它
        internal static bool Socks = false;
        internal static int SocksPort = 1080;
        // TUN 进程模式
        internal static bool Tun = false;
        internal static List<string> TunProcs = new List<string>();
        internal static string TunDns = "223.5.5.5,119.29.29.29";
        internal static string TunLocalDns = "";
        // 「启动程序」按钮：隧道就绪后打开的程序（AI 客户端等）
        internal static string LaunchPath = "";
        internal static string LaunchName = "";
        // B 机主机指纹记录在程序目录，而不是用户目录：整个文件夹拷走即用，重置时也只动这一个文件
        internal static string KnownHostsPath = Path.Combine(BaseDir, "queqiao_known_hosts");
        // 停止隧道后保留 hosts 映射：这些域名继续指向本机回环，不会被放行到内网
        internal static bool KeepHosts = true;
        internal static List<Rule> Rules = new List<Rule>();
        // 读取配置时发现的问题，启动后写进日志
        internal static List<string> Warnings = new List<string>();
        // 内置规则的版本：加新的内置条目时加 1。配置文件里记着上次见到的版本，旧配置在启动时把缺的内置规则补上
        internal const int DefaultsVersion = 2;
        internal static int SeenDefaultsVersion = DefaultsVersion;

        internal static void Load() { LoadFrom(IniPath); }

        // 从指定文件读取；默认是程序目录的 queqiao-a.ini（测试用临时文件）
        internal static void LoadFrom(string path)
        {
            Rules.Clear();
            Warnings.Clear();
            if (!File.Exists(path)) { SeenDefaultsVersion = DefaultsVersion; AddDefaults(); return; }
            // 没写 defver 的是旧版本的配置：按"后来新增的内置规则一条都没补过"处理，读完之后再补
            SeenDefaultsVersion = 0;
            string[] lines;
            try { lines = File.ReadAllLines(path, Encoding.UTF8); }
            catch (Exception ex) { SeenDefaultsVersion = DefaultsVersion; AddDefaults(); Warnings.Add("配置 " + path + " 读取失败，已使用默认值：" + ex.Message); return; }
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
                else if (k == "port") { int t; if (int.TryParse(v, out t)) Port = t; else Warnings.Add("ini 里的 port=" + v + " 不是数字，仍使用 " + Port + "。"); }
                else if (k == "user") User = v;
                else if (k == "key") KeyPath = v;
                else if (k == "nic") NicAlias = v;
                else if (k == "ip") LocalIp = v;
                else if (k == "prefix") { int t; if (int.TryParse(v, out t)) Prefix = t; }
                else if (k == "autonic") AutoNic = !(v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase));
                else if (k == "lan") LanAlias = v;
                else if (k == "isolate") Isolate = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                else if (k == "isolateexcept") IsolateExcept = v;
                else if (k == "socks") Socks = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                else if (k == "socksport") { int t; if (int.TryParse(v, out t)) SocksPort = t; }
                else if (k == "tun") Tun = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                else if (k == "tunprocs")
                {
                    TunProcs.Clear();
                    foreach (string p in v.Split(';'))
                    {
                        string q = p.Trim();
                        if (q.Length > 0) TunProcs.Add(q);
                    }
                }
                else if (k == "tundns") TunDns = v;
                else if (k == "tunlocaldns") TunLocalDns = v;
                // zcode= 是 1.0 的写法，继续认
                else if (k == "launch" || k == "zcode") LaunchPath = v;
                else if (k == "launchname") LaunchName = v;
                else if (k == "keephosts") KeepHosts = !(v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase));
                else if (k == "rules") rulesRaw = v;
                else if (k == "defver") { int t; if (int.TryParse(v, out t) && t >= 0) SeenDefaultsVersion = t; }
            }
            // 这里只做宽松读取，让旧配置里的行都能显示出来；严格校验放在启动隧道时。
            // 读不懂的行不悄悄丢掉：记下来，启动后写进日志
            int no = 0;
            if (rulesRaw.Length > 0)
            {
                foreach (string p in rulesRaw.Split(';'))
                {
                    if (p.Trim().Length == 0) continue;
                    no++;
                    string[] f = p.Split(',');
                    int lp, rp;
                    if (f.Length != 4 || !int.TryParse(f[2], out lp) || !int.TryParse(f[3], out rp) || f[0].Trim().Length == 0 || f[1].Trim().Length == 0)
                    {
                        Warnings.Add("rules 第 " + no + " 条无法识别，已忽略：" + p.Trim() + "。隧道只按剩下的规则工作。");
                        continue;
                    }
                    Rules.Add(new Rule(f[0].Trim(), f[1].Trim(), lp, rp) { Note = BuiltinRules.NoteOf(f[0].Trim()) });
                }
            }
            if (Rules.Count == 0)
            {
                if (no > 0) Warnings.Add("rules 里没有可用的规则，已改用内置的常用规则。");
                AddDefaults();
            }
            // 旧版本写下的配置：把后来新增的内置规则补上（只加不删），补过一次就记下版本，下次不再动
            if (Rules.Count > 0 && SeenDefaultsVersion < DefaultsVersion)
            {
                int added = BuiltinRules.MergeInto(Rules);
                SeenDefaultsVersion = DefaultsVersion;
                if (added > 0)
                {
                    Warnings.Add("已自动补充 " + added + " 条新内置的常用规则（智谱 GLM、Kimi、通义千问、Claude、OpenAI 等），不需要的可以在「流量规则」里删掉。");
                    string err = WriteMergedRules(path);
                    if (err != null) Warnings.Add(err);
                }
            }
        }

        internal static void AddDefaults()
        {
            Rules.Clear();
            Rules.AddRange(BuiltinRules.Defaults());
        }

        private static string RulesLine()
        {
            StringBuilder r = new StringBuilder();
            foreach (Rule x in Rules)
            {
                if (r.Length > 0) r.Append(";");
                r.Append(x.Host + "," + x.LocalIp + "," + x.LocalPort + "," + x.RemotePort);
            }
            return "rules=" + r.ToString();
        }

        // 自动补齐之后把结果写回原文件：只换 rules= 那一行、补一行 defver=。
        // 文件里的其它内容（注释、用户手工加的键）原样保留，所以不整个重写
        internal static string WriteMergedRules(string path)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                bool replaced = false;
                using (StringReader sr = new StringReader(File.ReadAllText(path, Encoding.UTF8)))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        string t = line.Trim();
                        if (t.StartsWith("rules=", StringComparison.OrdinalIgnoreCase)) { if (!replaced) sb.AppendLine(RulesLine()); replaced = true; }
                        else if (t.StartsWith("defver=", StringComparison.OrdinalIgnoreCase)) { /* 下面重新写 */ }
                        else sb.AppendLine(line);
                    }
                }
                if (!replaced) sb.AppendLine(RulesLine());
                sb.Append("defver=" + SeenDefaultsVersion + Environment.NewLine);
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                return null;
            }
            catch (Exception ex) { return "配置保存失败（" + path + "）：" + ex.Message; }
        }

        // 写回配置；失败时返回原因（程序放在只读目录、磁盘满等），调用方负责写进日志
        internal static string Save() { return SaveTo(IniPath); }

        internal static string SaveTo(string path)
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
            sb.AppendLine("autonic=" + (AutoNic ? "1" : "0"));
            sb.AppendLine("lan=" + LanAlias);
            sb.AppendLine("isolate=" + (Isolate ? "1" : "0"));
            sb.AppendLine("isolateexcept=" + IsolateExcept);
            sb.AppendLine("socks=" + (Socks ? "1" : "0"));
            sb.AppendLine("socksport=" + SocksPort);
            sb.AppendLine("tun=" + (Tun ? "1" : "0"));
            sb.AppendLine("tunprocs=" + string.Join(";", TunProcs.ToArray()));
            sb.AppendLine("tundns=" + TunDns);
            sb.AppendLine("tunlocaldns=" + TunLocalDns);
            sb.AppendLine("launch=" + LaunchPath);
            sb.AppendLine("launchname=" + LaunchName);
            sb.AppendLine("keephosts=" + (KeepHosts ? "1" : "0"));
            sb.AppendLine("defver=" + SeenDefaultsVersion);
            sb.AppendLine(RulesLine());
            try { File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false)); return null; }
            catch (Exception ex) { return "配置保存失败（" + path + "）：" + ex.Message; }
        }
    }

    // Job Object：把 ssh.exe、mihomo.exe 挂进"随本程序一起结束"的作业里，本程序无论怎么退出都不会留下孤儿进程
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

    // A 端主窗口。逻辑分在三个文件里：
    //   QueqiaoA.cs      隧道的建立、看门狗、hosts 读写、自检、退出
    //   QueqiaoA.Ui.cs   三个页面的搭建与排版、状态与流量显示、密钥和网卡操作
    //   QueqiaoA.Extras.cs  自动配置网卡、外网隔离、TUN 进程模式、启动程序
    internal partial class MainForm : ShellForm
    {
        private const string Caption = "鹊桥 A";

        // ---- 第 1 页：连接配置 ----
        private TextBox txtServer, txtPort, txtUser, txtKey, txtLocalIp, txtPrefix;
        private ComboBox cmbNic, cmbLan;
        private CheckBox chkAutoNic, chkIsolate, chkTun;
        private Label lblLanInfo, lblTunInfo;
        private Button btnApplyIp, btnDhcp, btnGenKey, btnPub, btnExport, btnTest, btnResetKey, btnManageTun, btnBrowseKey, btnRefreshNics, btnDetectLan;
        private Card cardLink, cardNic, cardLan, cardTun;

        // ---- 第 2 页：流量规则 ----
        private DataGridView grid;
        private TextBox txtSocksPort, txtIsolateExcept, txtLaunchPath;
        private CheckBox chkKeepHosts, chkSocks;
        private Button btnAddRow, btnDelRow, btnCleanHosts, btnAnalyze, btnBrowseLaunch, btnLaunch;
        private Card cardRules, cardProc, cardAdv;

        // ---- 第 3 页：运行监控 ----
        private Label lblStatus, lblConn, lblRate;
        private ActivityRing ring;
        private Sparkline spark;
        private TextBox txtLog;
        private Button btnStart, btnStop, btnCheck;
        private Card cardRun, cardTraffic, cardLog;

        private NotifyIcon tray;
        private System.Windows.Forms.Timer tmrWatch, tmrGuard, tmrStats;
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
        private bool nicAutoPicked;                 // 私有网卡不是用户选的，只是列表里的第一项
        private string lastSaveError;
        private int busyOps;                        // 正在进行的外部命令数（生成密钥、改网卡等）
        // 上一次启动隧道时用的规则。守护、重连、停止都以它为准：隧道运行期间界面上的规则改了也不影响正在运行的隧道
        private volatile List<Rule> activeRules;
        private int activeSocksPort;                // 运行中的隧道绑定的 SOCKS 端口（0 表示没有）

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

        // 外部命令的总出口（netsh、ipconfig…）。测试时换成只做记录的假实现，不碰真实的防火墙和路由
        internal static Func<string, string, int, Cmd.Result> Shell = Cmd.Run;

        internal static string HostsPath = Path.Combine(Environment.SystemDirectory, "drivers\\etc\\hosts");

        public MainForm()
            : base("QUEQIAO  ·  A 机 操作机", "v" + AppInfo.Version, new Size(720, 560), new Size(960, 600))
        {
            BuildPageLink();
            cmbNic.SelectedIndexChanged += NicChanged;
            cmbLan.SelectedIndexChanged += LanChanged;
            BuildPageRules();
            BuildPageMonitor();
            tray = MakeTray();
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (exiting) return;
                e.Cancel = true;
                Hide();
                tray.ShowBalloonTip(2000, Caption, "已最小化到托盘，隧道继续运行。", ToolTipIcon.Info);
            };
            FinishShell();

            log = new AppLog(txtLog, Path.Combine(AppInfo.Dir, "queqiao-a.log"));
            AppCfg.Load();
            LoadCfgToUi();
            RefreshNics();
            RefreshGrid();
            RefreshLan(false);
            UpdateStatus("已就绪", Color.DarkRed);
            Log("鹊桥 A 已启动。配置保存在程序目录 queqiao-a.ini。");
            foreach (string w in AppCfg.Warnings) Log("注意：" + w);
            if (!Net.IsAdmin()) Log("警告：当前不是管理员权限，写 hosts 和改网卡 IP 可能失败。");
            CleanResidue();
            ReportHostsState();
            tmrStats.Start();
        }

        private void ShowMe()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        // 「切换角色」：清理干净后退出，由入口带着参数重新启动自己（那时单实例互斥体已经释放）
        private void SwitchRole()
        {
            if (!Msg.Confirm("将停止隧道并退出，然后重新打开角色选择窗口。\r\n\r\n确定切换角色吗？", Caption)) return;
            exiting = true;
            Shutdown();
            tray.Visible = false;
            Close();
            Queqiao.Program.RelaunchArgs = "/role";
            Application.Exit();
        }

        private void ExitApp()
        {
            if (exiting) return;
            exiting = true;
            Shutdown();
            tray.Visible = false;
            Close();
            Application.Exit();
        }

        // 停掉隧道、TUN、看门狗和全部后台子进程，撤掉外网隔离规则。退出和切换角色共用
        private void Shutdown()
        {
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
            tmrStats.Stop();
            StopTun();
            RemoveIsolation();
            // 作业句柄一关，万一还有残留的 ssh.exe / mihomo.exe 会被系统立即结束
            JobObject.Close(job);
            job = IntPtr.Zero;
            if (chkKeepHosts != null && !chkKeepHosts.Checked)
            {
                // 退出时只试一次、不刷新 DNS 缓存：界面线程不能在这里久等；没清掉的话下次启动后还能点「清理 hosts」
                bool repaired;
                if (!UpdateHosts(activeRules ?? AppCfg.Rules, true, NewHostsIntent(), 1, false, out repaired))
                    Log("hosts 未能清理（可能被安全软件锁定），下次启动后可点「清理 hosts」。");
            }
        }

        // 宣告"用户有了新的意图"（启动 / 停止 / 清理）：排队中的 hosts 写入全部作废，返回给新操作用的代号
        private int NewHostsIntent()
        {
            lock (hostsLock) { return ++hostsEpoch; }
        }

        private void Log(string msg)
        {
            if (log != null) log.Write(msg);
        }

        private Cmd.Result Sh(string exe, string args, int timeoutMs)
        {
            return Shell(exe, args, timeoutMs);
        }

        private void UpdateStatus(string s, Color c)
        {
            Ui(delegate
            {
                lblStatus.Text = s;
                lblStatus.ForeColor = c;
                bool running = s.StartsWith("运行中", StringComparison.Ordinal);
                SetHead(s, c, running);
                if (s.Contains("正在启动")) ring.Mode = ActivityRing.RingState.Starting;
                else if (s.Contains("重连") || s.Contains("断开")) ring.Mode = ActivityRing.RingState.Reconnecting;
                else if (running) ring.Mode = ActivityRing.RingState.Running;
                else ring.Mode = ActivityRing.RingState.Stopped;
            });
        }

        private void SetRunningButtons(bool canStart)
        {
            btnStart.Enabled = canStart;
            btnStop.Enabled = !canStart;
        }

        // 配置保存失败不能悄无声息：写进日志，同一个原因只记一次
        private void ReportSave(string err)
        {
            if (err == null) return;
            if (err != lastSaveError) { lastSaveError = err; Log("警告：" + err); }
        }

        // ---------- 配置 / 规则 ----------

        // 正在把配置填进界面：这期间复选框的变化是程序自己造成的，不是用户改的，不要保存
        private bool loadingCfg;

        private void LoadCfgToUi()
        {
            loadingCfg = true;
            try
            {
                txtServer.Text = AppCfg.Server;
                txtPort.Text = AppCfg.Port.ToString();
                txtUser.Text = AppCfg.User;
                txtKey.Text = AppCfg.KeyPath;
                txtLocalIp.Text = AppCfg.LocalIp;
                txtPrefix.Text = AppCfg.Prefix.ToString();
                txtSocksPort.Text = AppCfg.SocksPort.ToString();
                txtIsolateExcept.Text = AppCfg.IsolateExcept;
                txtLaunchPath.Text = AppCfg.LaunchPath;
                chkKeepHosts.Checked = AppCfg.KeepHosts;
                chkSocks.Checked = AppCfg.Socks;
                chkIsolate.Checked = AppCfg.Isolate;
                chkAutoNic.Checked = AppCfg.AutoNic;
                chkTun.Checked = AppCfg.Tun;
            }
            finally { loadingCfg = false; }
            UpdateLaunchButton();
            UpdateTunInfo();
        }

        private class UiValues
        {
            public string Server, User, Key, Nic, Launch;
            public int Port, SocksPort;
            public List<Rule> Rules;
            public bool Socks, Tun;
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
            v.Launch = txtLaunchPath.Text.Trim();
            v.Socks = chkSocks.Checked;
            v.Tun = chkTun.Checked;
            RuleTable.ValidateEndpoint(v.Server, v.Port, v.User);
            RuleTable.ValidateKeyPath(v.Key);
            // SOCKS 端口：没勾 SOCKS 也没开 TUN 时不校验（用户可能根本没填）
            if (v.Socks || v.Tun)
            {
                if (!int.TryParse(txtSocksPort.Text.Trim(), out v.SocksPort)) throw new Exception("SOCKS 端口必须是数字。");
                RuleTable.ValidateSocksPort(v.SocksPort, v.Rules);
            }
            if (v.Tun && AppCfg.TunProcs.Count == 0)
                throw new Exception("已勾选 TUN 进程模式，但进程列表是空的。请点「管理进程…」加入要走隧道的程序，或者取消勾选。");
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
            AppCfg.LaunchPath = v.Launch;
            AppCfg.Socks = v.Socks;
            AppCfg.Tun = v.Tun;
            if (v.Socks || v.Tun) AppCfg.SocksPort = v.SocksPort;
            AppCfg.IsolateExcept = txtIsolateExcept.Text.Trim();
            AppCfg.Rules = v.Rules;
            ReportSave(AppCfg.Save());
            return AppCfg.Rules;
        }

        private void RefreshGrid()
        {
            grid.Rows.Clear();
            foreach (Rule r in AppCfg.Rules)
                grid.Rows.Add(r.Host, r.LocalIp, r.LocalPort.ToString(), r.RemotePort.ToString(), r.Note ?? "");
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
                    Rule parsed = RuleTable.Parse(h, lip, lp, rp);
                    parsed.Note = Convert.ToString(row.Cells[4].Value);
                    list.Add(parsed);
                }
                catch (Exception ex)
                {
                    throw new Exception("第 " + rowNo + " 行：" + ex.Message);
                }
            }
            RuleTable.ValidateAll(list);
            return list;
        }

        // TUN 模式和「启用 SOCKS5 代理」都要用 ssh 的动态转发
        private bool NeedSocks() { return AppCfg.Socks || AppCfg.Tun; }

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
                    if (!Msg.Confirm("还没有密钥，是否立即生成？生成后会自动启动隧道。", Caption)) return;
                    GenKeyAsync(true);
                    return;
                }
            }
            catch (Exception ex) { Msg.Warn(ex.Message, Caption); return; }

            starting = true;
            stopRequested = false;
            int epoch = NewHostsIntent();                  // 之前排队中的清理作废，以这次启动为准
            int gen = Interlocked.Increment(ref startGen);
            SetRunningButtons(false);
            UpdateStatus("正在启动隧道…", Color.DarkOrange);
            Log("正在启动隧道，共 " + rules.Count + " 条规则。");
            Thread t = new Thread(new ThreadStart(delegate() { StartWorker(rules, gen, epoch); }));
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

                int socksPort = NeedSocks() ? AppCfg.SocksPort : 0;

                // 启动时自动把所选网卡配成私有链路地址
                if (AppCfg.AutoNic)
                {
                    string nicErr = EnsureTunnelNic();
                    if (nicErr != null) throw new Exception(nicErr);
                }

                lock (tunnelLock)
                {
                    // 启动前先确认端口是空的：已被占用多半是别的程序占着，直接给出明确提示
                    string occupied = FindOccupied(rules, socksPort);
                    if (occupied != null)
                        throw new Exception("本地监听 " + occupied + " 已被其它程序占用。");
                    StartSshProcess(rules, socksPort);
                    mine = sshProc;
                }

                bool ok = WaitListeners(rules, socksPort, 8000);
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
                    activeSocksPort = socksPort;
                }
                hostsUnsynced = !synced;
                failures = 0;
                nextRetry = DateTime.MinValue;
                hostKeyMismatch = keyPermWarned = authWarned = false;
                if (socksPort > 0) Log("SOCKS5 代理已就绪：127.0.0.1:" + socksPort);

                // 外网隔离和 TUN 是附加能力：失败不影响隧道本身
                if (AppCfg.Isolate) ApplyIsolation(false);
                if (AppCfg.Tun)
                {
                    nextTunRetry = DateTime.MinValue;     // 新的一次启动：之前"不再重试"的结论作废
                    tunRestarts = 0;
                    if (!StartTun()) Log("TUN 进程模式未能启动，域名规则和 SOCKS 代理照常工作。");
                }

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
                    tray.ShowBalloonTip(2000, Caption, "隧道已启动。", ToolTipIcon.Info);
                });
                if (launchAfterStart)
                {
                    launchAfterStart = false;
                    Ui(LaunchNow);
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

        // 调用方必须持有 tunnelLock。socksPort > 0 时同时开一个 SOCKS5 动态转发
        private void StartSshProcess(List<Rule> rules, int socksPort)
        {
            KillSshLocked();     // 重连时把已经退出的旧进程对象收掉，免得句柄一直留着
            StringBuilder a = new StringBuilder();
            a.Append("-N -o ExitOnForwardFailure=yes -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=\"" + AppCfg.KnownHostsPath + "\" ");
            a.Append("-o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o ConnectTimeout=5 ");
            foreach (Rule r in rules)
                a.AppendFormat("-L {0}:{1}:{2}:{3} ", r.LocalIp, r.LocalPort, r.Host, r.RemotePort);
            if (socksPort > 0) a.Append("-D 127.0.0.1:" + socksPort + " ");
            a.AppendFormat("-i \"{0}\" -p {1} \"{2}@{3}\"", AppCfg.KeyPath, AppCfg.Port, AppCfg.User, AppCfg.Server);

            Process p = Cmd.Start(NeedTool("ssh.exe"), a.ToString(), delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data != null) OnSshLine(e.Data);
            }, Cmd.Utf8);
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
                Log("认证被拒绝：请确认 B 端已保存这台机器的公钥（「查看公钥」或「导出公钥」→ B 端「保存公钥」），且「用户」填的是 B 机上的管理员账户名。");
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

        private static string FindOccupied(List<Rule> rules, int socksPort)
        {
            foreach (Rule r in rules)
                if (Listening(r.LocalIp, r.LocalPort)) return r.Listener;
            if (socksPort > 0 && Listening("127.0.0.1", socksPort)) return "127.0.0.1:" + socksPort + "（SOCKS）";
            return null;
        }

        // 等所有本地监听就绪；只看监听端口，不去真正建连（建连会让 B 机向目标发起连接）
        private static bool WaitListeners(List<Rule> rules, int socksPort, int totalMs)
        {
            DateTime end = DateTime.Now.AddMilliseconds(totalMs);
            while (true)
            {
                if (AllListening(rules, socksPort)) return true;
                if (DateTime.Now >= end) return false;
                Thread.Sleep(200);
            }
        }

        private static bool AllListening(List<Rule> rules, int socksPort)
        {
            foreach (Rule r in rules)
                if (!Listening(r.LocalIp, r.LocalPort)) return false;
            return socksPort <= 0 || Listening("127.0.0.1", socksPort);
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
            bool alive;
            lock (tunnelLock) { alive = sshProc != null && !sshProc.HasExited; }
            if (alive) { WatchTun(); return; }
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
            int socksPort = activeSocksPort;
            // B 机长时间不在线时每几秒就会试一次，提示日志限流到 30 秒一条
            bool quiet = (DateTime.Now - lastReconnectLog).TotalSeconds < 30;
            lastReconnectLog = DateTime.Now;

            Process mine = null;
            lock (tunnelLock)
            {
                // 与「停止」互斥：要么这里先起 ssh（随后停止时会把它结束掉），要么停止先发生（这里直接放弃）
                if (stopRequested || !tunnelOn) return;
                string occupied = FindOccupied(rules, socksPort);
                if (occupied != null)
                {
                    if (!quiet) Log("无法重连：本地监听 " + occupied + " 被其它程序占用。");
                    return;
                }
                UpdateStatus("隧道断开，重连中…", Color.DarkOrange);
                if (!quiet) Log("隧道断开，正在重连…");
                StartSshProcess(rules, socksPort);
                mine = sshProc;
            }

            bool ok = WaitListeners(rules, socksPort, 8000);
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
            // 附加能力随之撤掉：TUN 引擎、外网隔离规则。收尾要等子进程退出、要跑外部命令，放到后台免得卡住界面
            if (tunOn || isolationOn)
            {
                Log("隧道已停止。正在关闭 TUN 并撤掉外网隔离规则…");
                Thread ex = new Thread(new ThreadStart(delegate() { StopTun(); RemoveIsolation(); }));
                ex.IsBackground = true;
                ex.Start();
            }
            SetRunningButtons(true);
            if (!wasRunning) { UpdateStatus("已停止", Color.DarkRed); return; }
            activeRules = null;
            activeSocksPort = 0;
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
            if (!Msg.Confirm(msg + "\r\n\r\n确定清理吗？", Caption)) return;
            if (tunnelOn || starting) StopTunnel();
            int epoch = NewHostsIntent();     // 停止时排队的清理（如果有）也以这一次为准
            Thread t = new Thread(new ThreadStart(delegate()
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
            // 内网网卡的地址变了（DHCP 换了地址、换了网线），隔离规则要跟着换
            if (AppCfg.Isolate) GuardIsolation();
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
                    if (repaired && flush) Sh("ipconfig", "/flushdns", 10000);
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

        // ---------- 自检 ----------

        private void SelfCheck()
        {
            UiValues v;
            // 只读不存：隧道运行期间，正在生效的规则不能被自检改动
            try { v = ReadUi(); }
            catch (Exception ex) { Msg.Warn(ex.Message, Caption); return; }
            List<Rule> rules = v.Rules;
            int socksPort = NeedSocks() ? AppCfg.SocksPort : 0;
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
                if (socksPort > 0)
                    sb.AppendLine("SOCKS5 127.0.0.1:" + socksPort + "  监听: " + (Listening("127.0.0.1", socksPort) ? "正常" : (tunnelOn ? "不通" : "隧道未运行")));
                foreach (string x in ExtrasCheck()) sb.AppendLine(x);
                string report = sb.ToString().TrimEnd();
                Log(report);
                Ui(delegate { Msg.Info(report, "自检结果"); });   // 弹窗必须在界面线程上
            });
            t.IsBackground = true;
            t.Start();
        }
    }
}
