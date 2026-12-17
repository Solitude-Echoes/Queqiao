using System;

namespace Queqiao
{
    // Windows 防火墙规则的增改删。规则文本在这里拼，真正的 netsh 调用由调用方传入（测试时换成只做记录的假实现）。
    // 实测（中文版 Windows 10）：netsh 匹配不到规则时退出码是 1，并在输出里说明"没有与指定标准相匹配的规则"——
    // 所以不能只看退出码，要同时看输出文字
    internal static class Firewall
    {
        // netsh 没有匹配到规则
        internal static bool NoRuleMatched(string output)
        {
            string o = output ?? "";
            return o.IndexOf("没有与指定标准相匹配", StringComparison.Ordinal) >= 0
                || o.IndexOf("No rules match", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // 把一条规则改成目标内容；同名规则不存在时新建。
        // 先更新、后新建（而不是先删后加）：同名规则已存在时整条规则原地改写，任何时刻都不会出现"没有规则"的空档
        internal static string Upsert(Func<string, Cmd.Result> netsh, string name, string dir, string action, string protocol, string extra)
        {
            Cmd.Result set = netsh("advfirewall firewall set rule name=\"" + name + "\" new dir=" + dir + " action=" + action + " protocol=" + protocol + " " + extra);
            if (set.TimedOut) return "更新防火墙规则「" + name + "」超时。";
            if (!NoRuleMatched(set.Output)) return set.Ok ? null : "更新防火墙规则「" + name + "」失败：" + set.Output;
            Cmd.Result add = netsh("advfirewall firewall add rule name=\"" + name + "\" dir=" + dir + " action=" + action + " protocol=" + protocol + " " + extra);
            return add.Ok ? null : "添加防火墙规则「" + name + "」失败：" + add.Output;
        }

        // 删除一条规则。规则本来就不存在也算成功（existed = false）。返回 null 或失败原因
        internal static string Remove(Func<string, Cmd.Result> netsh, string name, out bool existed)
        {
            Cmd.Result r = netsh("advfirewall firewall delete rule name=\"" + name + "\"");
            bool none = !r.TimedOut && NoRuleMatched(r.Output);
            existed = r.Ok && !none;
            if (r.Ok || none) return null;
            return "删除防火墙规则「" + name + "」失败：" + r.Output;
        }
    }
}
