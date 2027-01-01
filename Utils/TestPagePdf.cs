using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CloudPrintClient.Services;

namespace CloudPrintClient.Utils;

/**生成打印测试页*/
public static class TestPagePdf
{
    public static byte[] Generate(string clientId, DateTime utcNow, string printerName,
        string devicePath = "", string printerIp = "", string serverInfo = "",
        string printerStatus = "", string printParamInfo = "")
    {
        var sb = new StringBuilder();
        float y = 800;
        void Line(string text, float size, float x = 50, bool bold = false)
        {
            /**超长行截断*/
            if (text.Length > 96) text = text.Substring(0, 93) + "...";
            sb.Append("BT /").Append(bold ? "F2" : "F1").Append(' ').Append(size.ToString(CultureInfo.InvariantCulture))
              .Append(" Tf ").Append(x.ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(y.ToString(CultureInfo.InvariantCulture)).Append(" Td (")
              .Append(Escape(text)).Append(") Tj ET\n");
            y -= size + 7;
        }
        void Section(string text)
        {
            y -= 4;
            Line(text, 12, bold: true);
            y -= 2;
        }

        Line("Cloud Print Client - Test Page", 20, bold: true);
        y -= 2;
        Line("End-to-end print pipeline verification", 10);
        Line("==================================================================", 10);

        Section("[ Client Information ]");
        Line($"ClientId   : {clientId}", 11);
        Line($"Version    : {UpdateService.CurrentVersion}", 11);
        Line($"Local Time : {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}", 11);
        Line($"UTC Time   : {utcNow:yyyy-MM-dd HH:mm:ss} UTC", 11);
        Line($"Uptime     : {FormatUptime(TimeSpan.FromMilliseconds(RuntimeCompat.UptimeMilliseconds))}", 11);

        Section("[ Cloud Server ]");
        Line($"Server     : {(string.IsNullOrEmpty(serverInfo) ? "(not configured)" : serverInfo)}", 11);

        Section("[ Printer Information ]");
        Line($"Printer    : {(string.IsNullOrEmpty(printerName) ? "(not bound)" : printerName)}", 11);
        if (!string.IsNullOrEmpty(devicePath)) Line($"DevicePath : {devicePath}", 11);
        if (!string.IsNullOrEmpty(printerIp)) Line($"IP Address : {printerIp}", 11);
        Line($"Bound      : {(string.IsNullOrEmpty(printerName) ? "NO - please bind a printer first" : "YES")}", 11);
        if (!string.IsNullOrEmpty(printerStatus)) Line($"Status     : {printerStatus}", 11);

        if (!string.IsNullOrEmpty(printParamInfo))
        {
            Section("[ Print Parameter ]");
            foreach (var paramLine in printParamInfo.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                Line(paramLine, 11);
        }

        Section("[ System Information ]");
        foreach (var (label, value) in CollectSystemInfo())
            Line($"{label.PadRight(12)}: {value}", 11);

        Section("[ Verification ]");
        Line("If you can read this page, the print pipeline works correctly.", 11);
        Line("This confirms: printer bound -> PDF rendered -> spooler submitted.", 11);

        /**右下角模拟二维码*/
        var hash = RuntimeCompat.Sha256(Encoding.UTF8.GetBytes(clientId + "|" + utcNow.ToString("O")));
        const int n = 21, cell = 6;
        const float x0 = 430, y0 = 70;
        for (int r = 0; r < n; r++)
        {
            for (int c = 0; c < n; c++)
            {
                int bitIndex = (r * n + c) % (hash.Length * 8);
                bool bit = ((hash[bitIndex / 8] >> (bitIndex % 8)) & 1) == 1;
                bool finder = FinderCell(r, c);
                if (bit || finder)
                {
                    float x = x0 + c * cell;
                    float yy = y0 + (n - 1 - r) * cell;
                    sb.Append(x.ToString(CultureInfo.InvariantCulture)).Append(' ')
                      .Append(yy.ToString(CultureInfo.InvariantCulture)).Append(' ')
                      .Append(cell).Append(' ').Append(cell).Append(" re f\n");
                }
            }
        }
        sb.Append($"BT /F1 8 Tf {x0.ToString(CultureInfo.InvariantCulture)} {(y0 - 12).ToString(CultureInfo.InvariantCulture)} Td (Matrix = SHA256(ClientId + Time)) Tj ET\n");

        return BuildPdf(sb.ToString());
    }

    /**格式化运行时长*/
    private static string FormatUptime(TimeSpan t)
        => t.TotalDays >= 1
            ? $"{(int)t.TotalDays}d {t.Hours}h {t.Minutes}m"
            : $"{t.Hours}h {t.Minutes}m {t.Seconds}s";

    /**收集系统基本信息*/
    private static List<(string Label, string Value)> CollectSystemInfo()
    {
        var list = new List<(string, string)>
        {
            ("OS", RuntimeInformation.OSDescription),
            ("Machine Name", Environment.MachineName),
            ("User", Environment.UserName),
            ("OS Arch", RuntimeInformation.OSArchitecture.ToString()),
            (".NET Runtime", Environment.Version.ToString()),
            ("CPU Cores", Environment.ProcessorCount.ToString()),
        };

        /**查询CPU名称*/
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            foreach (var o in searcher.Get())
            {
                var cpu = o["Name"]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(cpu)) list.Add(("CPU", cpu!));
                break;
            }
        }
        catch { }

        /**查询物理内存*/
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
            foreach (var o in searcher.Get())
            {
                if (ulong.TryParse(o["TotalPhysicalMemory"]?.ToString(), out var bytes))
                    list.Add(("Memory", $"{bytes / 1073741824.0:F1} GB"));
                break;
            }
        }
        catch { }

        /**获取本机IPv4*/
        try
        {
            var ip = GetLocalIPv4();
            if (!string.IsNullOrEmpty(ip)) list.Add(("IPv4 Address", ip));
        }
        catch { }

        /**当前进程路径*/
        if (!string.IsNullOrEmpty(RuntimeCompat.ProcessPath))
            list.Add(("Process", RuntimeCompat.ProcessPath));

        return list;
    }

    /**获取本机IPv4地址*/
    private static string GetLocalIPv4()
    {
        var host = System.Net.Dns.GetHostName();
        foreach (var addr in System.Net.Dns.GetHostAddresses(host))
        {
            if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                return addr.ToString();
        }
        return "";
    }

    /**模拟二维码定位角*/
    private static bool FinderCell(int r, int c)
    {
        const int max = 20;
        return Ring(r, c, 0, 0) || Ring(r, c, max - 6, 0) || Ring(r, c, 0, max - 6);
    }

    private static bool Ring(int r, int c, int r0, int c0)
    {
        bool inOuter = r >= r0 && r < r0 + 7 && c >= c0 && c < c0 + 7;
        if (!inOuter) return false;
        bool inInner = r >= r0 + 2 && r < r0 + 5 && c >= c0 + 2 && c < c0 + 5;
        return inInner;
    }

    private static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var ch in s)
        {
            char c = ch > 255 ? '?' : ch; /**非Latin字符转问号*/
            if (c == '(' || c == ')' || c == '\\') sb.Append('\\').Append(c);
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static byte[] BuildPdf(string content)
    {
        var objs = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}endstream"
        };

        var pdf = new StringBuilder();
        pdf.Append("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objs.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(i + 1).Append(" 0 obj\n").Append(objs[i]).Append("\nendobj\n");
        }
        int xrefPos = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append("xref\n0 ").Append(objs.Count + 1).Append("\n");
        pdf.Append("0000000000 65535 f \n");
        foreach (var off in offsets) pdf.Append(off.ToString("D10")).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(objs.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n")
           .Append(xrefPos).Append("\n%%EOF");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
