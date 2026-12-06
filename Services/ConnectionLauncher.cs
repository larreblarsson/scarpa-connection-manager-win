using ScarpaConnectionManager.Models;
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace ScarpaConnectionManager.Services;

public static class ConnectionLauncher
{
    private static readonly Regex LogTokenRegex = new("%([NHUYMDhms])", RegexOptions.Compiled);

    public static string ResolveLogPath(ServerConfig cfg)
    {
        var template = string.IsNullOrWhiteSpace(cfg.LogPath)
            ? Path.Combine(AppPaths.LogDir, "%N.log")
            : cfg.LogPath.Trim();

        // Support ~/ paths if imported from Linux configs
        if (template.StartsWith("~/") || template.StartsWith("~\\"))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            template = Path.Combine(home, template[2..]);
        }

        // Single-pass replacement prevents values containing % tokens from being re-expanded
        var now = DateTime.Now;
        return LogTokenRegex.Replace(template, match => match.Groups[1].Value switch
        {
            "N" => Sanitize(string.IsNullOrWhiteSpace(cfg.Name) ? "Session" : cfg.Name),
            "H" => Sanitize(cfg.Host),
            "U" => Sanitize(cfg.User),
            "Y" => now.ToString("yyyy"),
            "M" => now.ToString("MM"),
            "D" => now.ToString("dd"),
            "h" => now.ToString("HH"),
            "m" => now.ToString("mm"),
            "s" => now.ToString("ss"),
            _ => match.Value
        });
    }

    private static string Sanitize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        char[] invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            sb.Append(Array.IndexOf(invalidChars, c) >= 0 ? '_' : c);
        }
        return sb.ToString().TrimEnd('.', ' ');
    }

    private static string StripNewlines(string s) => s.Replace("\r", "").Replace("\n", "");

    private static string FormatRdpAddress(string rawHost, int rdpPort)
    {
        string host = StripNewlines(rawHost.Trim());
        int port = rdpPort > 0 ? rdpPort : 3389;

        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            return $"[{host}]:{port}";

        if (host.StartsWith('['))
            return host.Contains("]:") ? host : $"{host}:{port}";

        if (host.Contains(':'))
            return host; // User already included :port

        return $"{host}:{port}";
    }

    public static void LaunchRdp(ServerConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.Host))
            throw new InvalidOperationException("Host address is required to launch an RDP session.");

        var sb = new StringBuilder();
        sb.AppendLine($"full address:s:{FormatRdpAddress(cfg.Host, cfg.RdpPort)}");

        if (!string.IsNullOrWhiteSpace(cfg.User))
            sb.AppendLine($"username:s:{StripNewlines(cfg.User.Trim())}");

        sb.AppendLine($"audiomode:i:{(cfg.RdpAudio ? 0 : 2)}");
        sb.AppendLine($"redirectclipboard:i:{(cfg.RdpClipboard ? 1 : 0)}");
        sb.AppendLine($"authentication level:i:{(cfg.RdpIgnoreCert ? 0 : 2)}");
        sb.AppendLine("prompt for credentials:i:1");

        string resolution = cfg.RdpResolution?.Trim() ?? "";
        if (resolution.Equals("Full Screen", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("screen mode id:i:2");
        }
        else
        {
            var wh = resolution.Split('x', 'X');
            if (wh.Length == 2 && int.TryParse(wh[0].Trim(), out var w) && int.TryParse(wh[1].Trim(), out var h))
            {
                sb.AppendLine("screen mode id:i:1");
                sb.AppendLine($"desktopwidth:i:{w}");
                sb.AppendLine($"desktopheight:i:{h}");
            }
        }

        if (cfg.RdpRedirectDrive)
        {
            if (string.IsNullOrWhiteSpace(cfg.RdpDrivePath) || cfg.RdpDrivePath.Trim() == "*")
            {
                sb.AppendLine("drivestoredirect:s:*");
            }
            else
            {
                string? root = Path.GetPathRoot(cfg.RdpDrivePath.Trim());
                if (!string.IsNullOrWhiteSpace(root))
                    sb.AppendLine($"drivestoredirect:s:{StripNewlines(root)};");
            }
        }

        AppPaths.EnsureDirectories();
        CleanupOldTempRdpFiles();

        var file = Path.Combine(Path.GetTempPath(), $"scarpa_{Guid.NewGuid():N}.rdp");
        File.WriteAllText(file, sb.ToString(), Encoding.Unicode);

        using var proc = Process.Start(new ProcessStartInfo("mstsc.exe", $"\"{file}\"") { UseShellExecute = true });
    }

    private static void CleanupOldTempRdpFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var oldFile in Directory.EnumerateFiles(Path.GetTempPath(), "scarpa_*.rdp"))
            {
                if (File.GetCreationTimeUtc(oldFile) < cutoff)
                    File.Delete(oldFile);
            }
        }
        catch { /* Ignore locked or inaccessible temp files */ }
    }
}