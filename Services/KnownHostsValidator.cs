using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Renci.SshNet.Common;

namespace ScarpaConnectionManager.Services;

public static class KnownHostsValidator
{
    private static readonly SemaphoreSlim _gate = new(1, 1);

    public static void HandleHostKey(HostKeyEventArgs e, string host, DispatcherQueue dispatcher, XamlRoot xamlRoot)
    {
        if (string.IsNullOrWhiteSpace(host) || dispatcher == null || xamlRoot == null || dispatcher.HasThreadAccess)
        {
            e.CanTrust = false;
            return;
        }

        string normalizedHost = host.Trim().ToLowerInvariant();
        string sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        string knownHostsFile = Path.Combine(sshDir, "known_hosts");
        string keyStr = Convert.ToBase64String(e.HostKey);
        string rawKeyType = e.HostKeyName;
        string openSshKeyType = NormalizeOpenSshKeyType(rawKeyType);

        _gate.Wait();
        try
        {
            // 1. Check if we already trust this server (or detect a changed key)
            var (status, existingLines) = CheckKnownHosts(knownHostsFile, normalizedHost, keyStr);
            if (status == HostCheckResult.Trusted)
            {
                e.CanTrust = true;
                return;
            }

            bool isKeyMismatch = status == HostCheckResult.Mismatch;

            // 2. Ask the user on the UI thread
            bool isTrusted = false;
            using var syncEvent = new ManualResetEventSlim(false);

            bool enqueued = dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    string sha256Fingerprint = Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
                    string md5Fingerprint = BitConverter.ToString(e.FingerPrint).Replace("-", ":").ToLowerInvariant();

                    string title = isKeyMismatch
                        ? "Security Alert - Host Key Changed!"
                        : "Security Alert - Unknown Host";

                    string warningHeader = isKeyMismatch
                        ? $"WARNING: The host key for '{normalizedHost}' has CHANGED!\nThis could indicate a man-in-the-middle attack or a reinstalled server.\n\n"
                        : $"The authenticity of host '{normalizedHost}' can't be established.\n\n";

                    var dialog = new ContentDialog
                    {
                        Title = title,
                        Content = warningHeader +
                                  $"Key type: {rawKeyType}\n" +
                                  $"SHA256: SHA256:{sha256Fingerprint}\n" +
                                  $"MD5: {md5Fingerprint}\n\n" +
                                  "Are you sure you want to continue connecting and trust this host?",
                        PrimaryButtonText = isKeyMismatch ? "Update Key and Connect" : "Trust and Connect",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = xamlRoot
                    };

                    if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                    {
                        isTrusted = true;
                        SaveHostKey(sshDir, knownHostsFile, existingLines, normalizedHost, openSshKeyType, keyStr, isKeyMismatch);
                    }
                }
                catch
                {
                    isTrusted = false;
                }
                finally
                {
                    try { syncEvent.Set(); } catch (ObjectDisposedException) { }
                }
            });

            if (!enqueued)
            {
                e.CanTrust = false;
                return;
            }

            syncEvent.Wait();
            e.CanTrust = isTrusted;
        }
        finally
        {
            _gate.Release();
        }
    }

    private enum HostCheckResult
    {
        Unknown,
        Trusted,
        Mismatch
    }

    private static (HostCheckResult Status, List<string> Lines) CheckKnownHosts(string knownHostsFile, string normalizedHost, string keyStr)
    {
        if (!File.Exists(knownHostsFile))
            return (HostCheckResult.Unknown, new List<string>());

        var lines = File.ReadAllLines(knownHostsFile).ToList();
        bool foundHostWithDifferentKey = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                continue;

            var hosts = parts[0].Split(',', StringSplitOptions.RemoveEmptyEntries);
            bool hostMatches = hosts.Any(h => string.Equals(h.Trim(), normalizedHost, StringComparison.OrdinalIgnoreCase));
            if (!hostMatches)
                continue;

            if (string.Equals(parts[2], keyStr, StringComparison.Ordinal))
                return (HostCheckResult.Trusted, lines);

            foundHostWithDifferentKey = true;
        }

        return (foundHostWithDifferentKey ? HostCheckResult.Mismatch : HostCheckResult.Unknown, lines);
    }

    private static void SaveHostKey(
        string sshDir,
        string knownHostsFile,
        List<string> existingLines,
        string normalizedHost,
        string keyType,
        string keyStr,
        bool replaceExisting)
    {
        Directory.CreateDirectory(sshDir);
        string newEntry = $"{normalizedHost} {keyType} {keyStr}";

        if (replaceExisting && existingLines.Count > 0)
        {
            var updated = new List<string>(existingLines.Count + 1);
            foreach (var rawLine in existingLines)
            {
                var trimmed = rawLine.Trim();
                var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (trimmed.Length > 0 && !trimmed.StartsWith('#') && parts.Length >= 3)
                {
                    var hosts = parts[0].Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Where(h => !string.Equals(h.Trim(), normalizedHost, StringComparison.OrdinalIgnoreCase))
                        .ToArray();

                    if (hosts.Length == 0)
                        continue; // Remove superseded single-host line

                    if (hosts.Length != parts[0].Split(',').Length)
                    {
                        // Keep remaining comma-separated aliases intact
                        updated.Add($"{string.Join(",", hosts)} {string.Join(" ", parts.Skip(1))}");
                        continue;
                    }
                }
                updated.Add(rawLine);
            }

            updated.Add(newEntry);
            File.WriteAllLines(knownHostsFile, updated);
            return;
        }

        // Ensure a newline precedes our entry if an existing file lacks a trailing newline
        string prefix = "";
        if (File.Exists(knownHostsFile))
        {
            var info = new FileInfo(knownHostsFile);
            if (info.Length > 0)
            {
                using var fs = new FileStream(knownHostsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Seek(-1, SeekOrigin.End);
                int lastByte = fs.ReadByte();
                if (lastByte != '\n')
                    prefix = Environment.NewLine;
            }
        }

        File.AppendAllText(knownHostsFile, $"{prefix}{newEntry}{Environment.NewLine}");
    }

    private static string NormalizeOpenSshKeyType(string keyType) => keyType switch
    {
        "rsa-sha2-256" or "rsa-sha2-512" => "ssh-rsa",
        _ => keyType
    };
}