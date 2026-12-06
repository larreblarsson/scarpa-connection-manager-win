using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using ScarpaConnectionManager.Models;

namespace ScarpaConnectionManager.Services;

public static class RdpService
{
    private static readonly SemaphoreSlim _defaultRdpLock = new(1, 1);
    private static int _activeRdpSessions = 0;

    public static async Task LaunchAsync(ServerConfig config, string? password)
    {
        if (string.IsNullOrWhiteSpace(config.Host))
            throw new InvalidOperationException("Host address is required to launch an RDP session.");

        string targetHost = config.Host.Trim();
        int targetPort = config.RdpPort > 0 ? config.RdpPort : 3389;
        string formattedAddress = FormatHostPort(targetHost, targetPort);

        Debug.WriteLine($"[RdpService] Initiating RDP Launch sequence for {formattedAddress}...");

        // 1. PREPARE DEFAULT.RDP TEMPLATE (reference-counted so concurrent sessions don't clobber Default_backup.rdp)
        var rdpLines = BuildRdpLines(config, formattedAddress);
        await AcquireDefaultRdpAsync(rdpLines);

        bool credentialStored = false;
        try
        {
            // 2. SECURELY INJECT CREDENTIALS
            if (!string.IsNullOrEmpty(password) && !string.IsNullOrWhiteSpace(config.User))
            {
                RunCmdKey($"/generic:TERMSRV/{targetHost}", $"/user:{config.User.Trim()}", $"/pass:{password}");
                credentialStored = true;
            }

            // 3. SUPPRESS POPUPS
            SuppressRdpPrompts(targetHost, targetPort);

            // 4. LAUNCH RDP
            Debug.WriteLine($"[RdpService] Launching mstsc.exe /v:{formattedAddress}...");
            using var mstscProc = Process.Start(new ProcessStartInfo
            {
                FileName = "mstsc.exe",
                Arguments = $"/v:{formattedAddress}",
                UseShellExecute = false
            });

            // 5. WAIT FOR RDP SESSION TO ESTABLISH AND CLOSE
            IPAddress[] targetIps = await ResolveTargetIpsAsync(targetHost);
            Debug.WriteLine($"[RdpService] Waiting for MSTSC to establish a TCP connection to {targetHost}:{targetPort}...");
            bool isConnected = false;

            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(2000);
                if (IsRdpConnectionActive(targetIps, targetPort))
                {
                    Debug.WriteLine("[RdpService] TCP Connection successfully established! Holding method open...");
                    isConnected = true;
                    break;
                }

                if (mstscProc != null && mstscProc.HasExited)
                {
                    Debug.WriteLine("[RdpService] mstsc.exe exited before establishing a connection.");
                    break;
                }
            }

            if (isConnected)
            {
                while (IsRdpConnectionActive(targetIps, targetPort))
                {
                    await Task.Delay(3000);
                }
                Debug.WriteLine("[RdpService] TCP Connection closed by user. Initiating cleanup...");
                await Task.Delay(1500);
            }
            else
            {
                Debug.WriteLine("[RdpService] TIMEOUT or early exit: mstsc.exe did not maintain a TCP connection.");
            }
        }
        finally
        {
            // 6. CLEANUP
            await ReleaseDefaultRdpAsync();

            if (credentialStored)
            {
                RunCmdKey($"/delete:TERMSRV/{targetHost}");
            }

            Debug.WriteLine("[RdpService] RDP Launch sequence and cleanup complete.");
        }
    }

    private static List<string> BuildRdpLines(ServerConfig config, string formattedAddress)
    {
        var rdpLines = new List<string>
        {
            $"full address:s:{formattedAddress}",
            $"username:s:{(string.IsNullOrWhiteSpace(config.User) ? "" : config.User.Trim())}",
            $"redirectclipboard:i:{(config.RdpClipboard ? 1 : 0)}",
            $"audiomode:i:{(config.RdpAudio ? 0 : 2)}",
            "transport type:i:1",
            $"authentication level:i:{(config.RdpIgnoreCert ? 0 : 2)}",
            "redirectprinters:i:0",
            "redirectsmartcards:i:0",
            "redirectwebauthn:i:0"
        };

        string resolution = config.RdpResolution?.Trim() ?? "";
        if (resolution.Equals("Full Screen", StringComparison.OrdinalIgnoreCase))
        {
            rdpLines.Add("screen mode id:i:2");
        }
        else if (resolution.Contains('x', StringComparison.OrdinalIgnoreCase))
        {
            var parts = resolution.Split('x', 'X');
            if (parts.Length == 2 &&
                int.TryParse(parts[0].Trim(), out int width) &&
                int.TryParse(parts[1].Trim(), out int height) &&
                width > 0 && height > 0)
            {
                rdpLines.Add("screen mode id:i:1");
                rdpLines.Add($"desktopwidth:i:{width}");
                rdpLines.Add($"desktopheight:i:{height}");
            }
        }

        if (config.RdpRedirectDrive && !string.IsNullOrWhiteSpace(config.RdpDrivePath))
        {
            string rawDriveStr = config.RdpDrivePath.Trim();
            if (rawDriveStr == "*")
            {
                rdpLines.Add("drivestoredirect:s:*");
            }
            else
            {
                var drives = rawDriveStr
                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(d => d.Replace(":\\", "").Replace("\\", "").Replace(":", "").Trim())
                    .Where(d => d.Length > 0)
                    .Select(d => $"{d}:");

                string driveList = string.Join(";", drives);
                if (!string.IsNullOrEmpty(driveList))
                    rdpLines.Add($"drivestoredirect:s:{driveList};");
            }
        }

        return rdpLines;
    }

    private static string FormatHostPort(string host, int port)
    {
        bool isIpv6 = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
        string formattedHost = isIpv6 ? $"[{host}]" : host;
        return port == 3389 ? formattedHost : $"{formattedHost}:{port}";
    }

    private static async Task AcquireDefaultRdpAsync(List<string> rdpLines)
    {
        await _defaultRdpLock.WaitAsync();
        try
        {
            string docsFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string defaultRdpPath = Path.Combine(docsFolder, "Default.rdp");
            string backupRdpPath = Path.Combine(docsFolder, "Default_backup.rdp");

            if (_activeRdpSessions == 0 && File.Exists(defaultRdpPath))
            {
                try
                {
                    File.SetAttributes(defaultRdpPath, FileAttributes.Normal);
                    File.Copy(defaultRdpPath, backupRdpPath, overwrite: true);
                }
                catch { }
            }

            _activeRdpSessions++;

            if (File.Exists(defaultRdpPath))
            {
                try { File.SetAttributes(defaultRdpPath, FileAttributes.Normal); } catch { }
            }

            // mstsc.exe expects UTF-16 LE for Default.rdp
            await File.WriteAllLinesAsync(defaultRdpPath, rdpLines, Encoding.Unicode);
            try { File.SetAttributes(defaultRdpPath, File.GetAttributes(defaultRdpPath) | FileAttributes.Hidden); } catch { }
        }
        finally
        {
            _defaultRdpLock.Release();
        }
    }

    private static async Task ReleaseDefaultRdpAsync()
    {
        await _defaultRdpLock.WaitAsync();
        try
        {
            _activeRdpSessions = Math.Max(0, _activeRdpSessions - 1);
            if (_activeRdpSessions > 0)
                return;

            string docsFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string defaultRdpPath = Path.Combine(docsFolder, "Default.rdp");
            string backupRdpPath = Path.Combine(docsFolder, "Default_backup.rdp");

            if (File.Exists(backupRdpPath))
            {
                File.SetAttributes(defaultRdpPath, FileAttributes.Normal);
                File.Copy(backupRdpPath, defaultRdpPath, overwrite: true);
                File.Delete(backupRdpPath);
                File.SetAttributes(defaultRdpPath, File.GetAttributes(defaultRdpPath) | FileAttributes.Hidden);
            }
            else if (File.Exists(defaultRdpPath))
            {
                File.SetAttributes(defaultRdpPath, FileAttributes.Normal);
                File.Delete(defaultRdpPath);
            }
        }
        catch { }
        finally
        {
            _defaultRdpLock.Release();
        }
    }

    private static void RunCmdKey(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmdkey.exe",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
        }
        catch { }
    }

    private static void SuppressRdpPrompts(string targetHost, int targetPort)
    {
        try
        {
            using var devKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Terminal Server Client\LocalDevices");
            if (devKey != null)
            {
                devKey.SetValue(targetHost, -1, RegistryValueKind.DWord);
                devKey.SetValue($"{targetHost}:{targetPort}", -1, RegistryValueKind.DWord);
            }

            using var consentKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Terminal Server Client");
            consentKey?.SetValue("RdpLaunchConsentAccepted", 1, RegistryValueKind.DWord);

            using var policyKey = Registry.CurrentUser.CreateSubKey(@"Software\Policies\Microsoft\Windows NT\Terminal Services\Client");
            policyKey?.SetValue("RedirectionWarningDialogVersion", 1, RegistryValueKind.DWord);
        }
        catch { }
    }

    private static async Task<IPAddress[]> ResolveTargetIpsAsync(string host)
    {
        if (IPAddress.TryParse(host, out var ip))
            return new[] { ip };

        try
        {
            return await Dns.GetHostAddressesAsync(host);
        }
        catch
        {
            return Array.Empty<IPAddress>();
        }
    }

    private static bool IsRdpConnectionActive(IPAddress[] targetIps, int port)
    {
        try
        {
            var connections = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections();
            return connections.Any(c =>
                c.State == TcpState.Established &&
                c.RemoteEndPoint.Port == port &&
                (targetIps.Length == 0 || targetIps.Any(ip => ip.Equals(c.RemoteEndPoint.Address))));
        }
        catch
        {
            return false;
        }
    }
}