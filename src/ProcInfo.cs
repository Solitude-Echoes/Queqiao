using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Queqiao;

namespace QueqiaoA
{
    internal class ProcEntry
    {
        public int Pid;
        public string Name;
        public string Path;        // 取不到时为空串（系统进程、已退出的进程）
    }

    internal class TcpConn
    {
        public string LocalIp, RemoteIp;
        public int LocalPort, RemotePort;
        public TcpState State;
        public int Pid;
    }

    // 进程、进程的 TCP 连接、系统 DNS 缓存：给「进程分析」用。
    // 连接表直接问系统接口，不解析 netstat 的文字输出（那份输出随系统语言变）
    internal static class ProcInfo
    {
        // 数据来源。截图工具和测试换成固定的示例数据，不读这台机器上真实的进程
        internal static Func<List<ProcEntry>> ProcessLister = Processes;
        internal static Func<List<TcpConn>> TcpLister = TcpOwners;
        internal static Func<Dictionary<string, string>> DnsCacheLister = DnsCache;

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool bOrder, int ulAf, int tableClass, uint reserved);

        private const int AfInet = 2;
        private const int TcpTableOwnerPidAll = 5;
        private const uint ErrorInsufficientBuffer = 122;
        private const int RowSize = 24;      // MIB_TCPROW_OWNER_PID：6 个 DWORD

        internal static List<ProcEntry> Processes()
        {
            List<ProcEntry> list = new List<ProcEntry>();
            foreach (Process p in Process.GetProcesses())
            {
                ProcEntry e = new ProcEntry();
                try { e.Pid = p.Id; e.Name = p.ProcessName; } catch { continue; }
                try { e.Path = p.MainModule.FileName; } catch { e.Path = ""; }
                list.Add(e);
            }
            list.Sort(delegate(ProcEntry a, ProcEntry b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            return list;
        }

        // 全部 TCP 连接及其所属进程
        internal static List<TcpConn> TcpOwners()
        {
            List<TcpConn> list = new List<TcpConn>();
            try
            {
                int size = 0;
                uint r = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
                if (r != 0 && r != ErrorInsufficientBuffer) return list;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (size <= 0) return list;
                    IntPtr buf = Marshal.AllocHGlobal(size);
                    try
                    {
                        r = GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
                        if (r == ErrorInsufficientBuffer) continue;      // 表在两次调用之间变大了，换个大点的缓冲重来
                        if (r != 0) return list;
                        int n = Marshal.ReadInt32(buf);
                        for (int i = 0; i < n; i++)
                        {
                            IntPtr row = new IntPtr(buf.ToInt64() + 4 + i * RowSize);
                            int state = Marshal.ReadInt32(row, 0);
                            uint local = unchecked((uint)Marshal.ReadInt32(row, 4));
                            int localPort = Marshal.ReadInt32(row, 8);
                            uint remote = unchecked((uint)Marshal.ReadInt32(row, 12));
                            int remotePort = Marshal.ReadInt32(row, 16);
                            int pid = Marshal.ReadInt32(row, 20);
                            if (state == (int)TcpState.Listen) continue;
                            TcpConn c = new TcpConn();
                            c.State = (TcpState)state;
                            c.LocalIp = Net.FromUint(local);
                            c.RemoteIp = Net.FromUint(remote);
                            c.LocalPort = Port(localPort);
                            c.RemotePort = Port(remotePort);
                            c.Pid = pid;
                            list.Add(c);
                        }
                        return list;
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            catch { }
            return list;
        }

        // 网络字节序的 16 位端口
        private static int Port(int raw)
        {
            return ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
        }

        private static readonly Regex IpRe = new Regex(@"^\d{1,3}(\.\d{1,3}){3}$", RegexOptions.Compiled);

        // 系统的 DNS 缓存：IP -> 域名。拿不到（没有缓存或命令不可用）时返回空表
        internal static Dictionary<string, string> DnsCache()
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Cmd.Result r = Cmd.Run("powershell.exe",
                "-NoProfile -NonInteractive -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8; Get-DnsClientCache -ErrorAction SilentlyContinue | ForEach-Object { $_.Entry + '|' + $_.Data }\"",
                20000, Cmd.Utf8);
            foreach (string raw in r.Output.Split('\n'))
            {
                string line = raw.Trim();
                int bar = line.IndexOf('|');
                if (bar <= 0) continue;
                string name = line.Substring(0, bar).Trim().TrimEnd('.');
                string data = line.Substring(bar + 1).Trim();
                if (name.Length == 0 || !IpRe.IsMatch(data)) continue;      // 只要 A 记录
                if (!map.ContainsKey(data)) map[data] = name;
            }
            return map;
        }

        // 这个连接是不是本机/内网里的目标：这些不走隧道
        internal static bool IsLocalTarget(string ip)
        {
            uint v;
            if (!Net.TryToUint(ip, out v)) return true;
            return Net.InSubnet(v, 0x7F000000u, 8) || Net.InSubnet(v, 0x0A000000u, 8) || Net.InSubnet(v, 0xAC100000u, 12)
                || Net.InSubnet(v, 0xC0A80000u, 16) || Net.InSubnet(v, 0xA9FE0000u, 16) || Net.InSubnet(v, 0x00000000u, 8)
                || Net.InSubnet(v, 0x64400000u, 10) || (v & 0xF0000000u) == 0xE0000000u;
        }
    }
}
