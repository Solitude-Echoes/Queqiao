using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using Queqiao;

namespace QueqiaoA
{
    // 外网隔离：隧道运行期间，阻断本机经内网网卡直接访问公网（内网、DNS、网关、远程桌面会话不受影响）。
    // 这里只做地址段的计算和 netsh 子命令的拼装，真正执行由调用方负责

    internal static class IsolatePolicy
    {
        internal const string RuleTcp = "Queqiao Isolate Public TCP";
        internal const string RuleUdp = "Queqiao Isolate Public UDP";
        internal const string RuleTcp6 = "Queqiao Isolate Public TCP v6";
        internal const string RuleUdp6 = "Queqiao Isolate Public UDP v6";

        internal static readonly string[] AllRules = { RuleTcp, RuleUdp, RuleTcp6, RuleUdp6 };

        // IPv6 全球单播地址：2000::/3
        internal const string PublicV6 = "2000::/3";

        // 天生不阻断的 IPv4 地址段：本网络、私有、运营商级 NAT、回环、链路本地。组播（224/4）和其后的保留段（240/4）也不碰
        private static readonly uint[,] NeverBlock =
        {
            { 0x00000000u, 8 }, { 0x0A000000u, 8 }, { 0x64400000u, 10 }, { 0x7F000000u, 8 }, { 0xA9FE0000u, 16 },
            { 0xAC100000u, 12 }, { 0xC0A80000u, 16 }, { 0xC6120000u, 15 }, { 0xE0000000u, 4 }, { 0xF0000000u, 4 }
        };

        // 需要阻断的 IPv4 地址段 = 全部地址 − NeverBlock − allowed（CIDR 列表）。返回 netsh 认的 "起-止" 形式
        internal static List<string> BlockedRanges(List<string> allowedCidrs)
        {
            List<KeyValuePair<uint, uint>> allow = new List<KeyValuePair<uint, uint>>();
            for (int i = 0; i < NeverBlock.GetLength(0); i++)
            {
                int prefix = (int)NeverBlock[i, 1];
                uint net = NeverBlock[i, 0];
                allow.Add(new KeyValuePair<uint, uint>(net, net | ~Net.MaskOf(prefix)));
            }
            foreach (string c in allowedCidrs ?? new List<string>())
            {
                uint net; int prefix;
                if (!Net.TryParseCidr(c, out net, out prefix)) continue;
                allow.Add(new KeyValuePair<uint, uint>(net, net | ~Net.MaskOf(prefix)));
            }
            allow.Sort(delegate(KeyValuePair<uint, uint> a, KeyValuePair<uint, uint> b) { return a.Key.CompareTo(b.Key); });

            List<string> result = new List<string>();
            uint next = 0;                     // 下一个还没被放行的地址
            foreach (KeyValuePair<uint, uint> a in allow)
            {
                if (a.Key > next) result.Add(Range(next, a.Key - 1));
                if (a.Value >= next) next = a.Value + 1;      // a.Value == 0xFFFFFFFF 时溢出回 0，循环随即结束
                if (next == 0) break;
            }
            if (next != 0 && next <= 0xFFFFFFFFu) result.Add(Range(next, 0xFFFFFFFFu));
            return result;
        }

        // 只剩一个地址时就写单个地址（例外网段把范围夹得很窄时会出现）
        private static string Range(uint lo, uint hi)
        {
            return lo == hi ? Net.FromUint(lo) : Net.FromUint(lo) + "-" + Net.FromUint(hi);
        }

        // "例外网段"输入框的内容：逗号、分号或空格分隔的 CIDR 或单个地址
        internal static List<string> ParseExceptions(string text, out string error)
        {
            error = null;
            List<string> list = new List<string>();
            foreach (string p in (text ?? "").Split(new char[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                uint net; int prefix;
                if (!Net.TryParseCidr(p, out net, out prefix)) { error = "例外网段格式无效：" + p + "（应形如 10.0.0.0/8 或 203.0.113.0/24）"; return null; }
                string cidr = Net.Cidr(net, prefix);
                if (!list.Contains(cidr)) list.Add(cidr);
            }
            return list;
        }

        // netsh 的 remoteip= / localip= 片段：逗号分隔
        internal static string Join(List<string> items) { return string.Join(",", items.ToArray()); }
    }
}
