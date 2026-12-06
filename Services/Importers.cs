using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using ScarpaConnectionManager.Models;

namespace ScarpaConnectionManager.Services;

/// <summary>Ports of parse_securecrt_xml / parse_putty_reg / MobaXterm import.</summary>
public static class Importers
{
    public static List<ServerConfig> FromSecureCrtXml(string filePath)
    {
        var result = new List<ServerConfig>();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreWhitespace = true
        };

        using var reader = XmlReader.Create(filePath, settings);
        var doc = XDocument.Load(reader);

        void Walk(XElement node, string folderPath)
        {
            foreach (var key in node.Elements("key"))
            {
                var name = (string?)key.Attribute("name") ?? "";
                var host = key.Elements("string").FirstOrDefault(e => (string?)e.Attribute("name") == "Hostname")?.Value;

                if (!string.IsNullOrWhiteSpace(host))
                {
                    var user = key.Elements("string").FirstOrDefault(e => (string?)e.Attribute("name") == "Username")?.Value ?? "";

                    var passwordRaw = key.Elements("string").FirstOrDefault(e =>
                        (string?)e.Attribute("name") == "Password V2" ||
                        (string?)e.Attribute("name") == "Password" ||
                        (string?)e.Attribute("name") == "[SSH2] Password V2" ||
                        (string?)e.Attribute("name") == "[SSH2] Password")?.Value ?? "";

                    var password = DecryptSecureCrtPassword(passwordRaw);

                    var portRaw = key.Elements("dword").FirstOrDefault(e => (string?)e.Attribute("name") == "[SSH2] Port")?.Value
                               ?? key.Elements("dword").FirstOrDefault(e => (string?)e.Attribute("name") == "Port")?.Value;

                    var port = 22;
                    if (!string.IsNullOrWhiteSpace(portRaw))
                    {
                        if (!int.TryParse(portRaw, out port))
                        {
                            int.TryParse(portRaw, System.Globalization.NumberStyles.HexNumber, null, out port);
                        }
                    }
                    if (port <= 0) port = 22;

                    result.Add(new ServerConfig
                    {
                        Name = name,
                        Host = host.Trim(),
                        User = user,
                        Password = password.ToSecureString(),
                        Port = port,
                        AuthMethod = "password",
                        Folder = string.IsNullOrEmpty(folderPath) ? AppPaths.RootFolder : folderPath
                    });
                }
                else
                {
                    var safeFolderName = name.Replace('/', '_');
                    Walk(key, string.IsNullOrEmpty(folderPath) ? safeFolderName : $"{folderPath}/{safeFolderName}");
                }
            }
        }

        var sessions = string.Equals((string?)doc.Root?.Attribute("name"), "Sessions", StringComparison.Ordinal)
            ? doc.Root
            : doc.Root?.Elements("key").FirstOrDefault(e => (string?)e.Attribute("name") == "Sessions");

        if (sessions != null) Walk(sessions, "");

        return result;
    }

    // --- NATIVE SECURECRT DECRYPTOR ---
    private static string DecryptSecureCrtPassword(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";

        try
        {
            // SecureCRT V2 uses AES-256-CBC
            if (raw.StartsWith("02:"))
            {
                string hex = raw.Substring(3);
                byte[] ciphered = Convert.FromHexString(hex);
                if (ciphered.Length < 16 || ciphered.Length % 16 != 0) return "";

                byte[] key = SHA256.HashData(Array.Empty<byte>());
                byte[] iv = new byte[16];
                byte[]? decrypted = null;

                try
                {
                    using var aes = Aes.Create();
                    aes.Key = key;
                    aes.IV = iv;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.None;

                    using var decryptor = aes.CreateDecryptor();
                    decrypted = decryptor.TransformFinalBlock(ciphered, 0, ciphered.Length);

                    int len = BitConverter.ToInt32(decrypted, 0);
                    if (len > 0 && len <= decrypted.Length - 4)
                    {
                        string decoded = Encoding.UTF8.GetString(decrypted, 4, len);
                        return decoded.Replace("\0", "");
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                    if (decrypted != null) CryptographicOperations.ZeroMemory(decrypted);
                }
            }
            // SecureCRT V1 uses a double-pass Blowfish-CBC
            else if (raw.StartsWith("u", StringComparison.OrdinalIgnoreCase))
            {
                string hex = raw.Substring(1);
                byte[] ciphered = Convert.FromHexString(hex);
                if (ciphered.Length <= 8) return "";

                byte[] key1 = { 0x24, 0xa6, 0x3d, 0xde, 0x5b, 0xd3, 0xb3, 0x82, 0x9c, 0x7e, 0x06, 0xf4, 0x08, 0x16, 0xaa, 0x07 };
                byte[] key2 = { 0x5f, 0xb0, 0x45, 0xa2, 0x94, 0x17, 0xd9, 0x16, 0xc6, 0xc6, 0xa2, 0xff, 0x06, 0x41, 0x82, 0xb7 };
                byte[] iv = new byte[8];
                byte[]? step1 = null;
                byte[]? trimmed = null;
                byte[]? step2 = null;

                try
                {
                    var engine1 = new Org.BouncyCastle.Crypto.BufferedBlockCipher(new Org.BouncyCastle.Crypto.Modes.CbcBlockCipher(new Org.BouncyCastle.Crypto.Engines.BlowfishEngine()));
                    engine1.Init(false, new Org.BouncyCastle.Crypto.Parameters.ParametersWithIV(new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key1), iv));
                    step1 = engine1.DoFinal(ciphered);
                    if (step1.Length <= 8) return "";

                    trimmed = new byte[step1.Length - 8];
                    Array.Copy(step1, 4, trimmed, 0, trimmed.Length);

                    var engine2 = new Org.BouncyCastle.Crypto.BufferedBlockCipher(new Org.BouncyCastle.Crypto.Modes.CbcBlockCipher(new Org.BouncyCastle.Crypto.Engines.BlowfishEngine()));
                    engine2.Init(false, new Org.BouncyCastle.Crypto.Parameters.ParametersWithIV(new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key2), iv));
                    step2 = engine2.DoFinal(trimmed);

                    string result = Encoding.Unicode.GetString(step2);
                    int nullIdx = result.IndexOf('\0');
                    return nullIdx >= 0 ? result.Substring(0, nullIdx) : result.Replace("\0", "");
                }
                finally
                {
                    if (step1 != null) CryptographicOperations.ZeroMemory(step1);
                    if (trimmed != null) CryptographicOperations.ZeroMemory(trimmed);
                    if (step2 != null) CryptographicOperations.ZeroMemory(step2);
                }
            }
            else if (!raw.StartsWith("03:"))
            {
                return raw.Replace("\0", "");
            }
        }
        catch
        {
            // Fail silently on decryption errors
        }

        return "";
    }

    /// <summary>Reads live PuTTY sessions straight out of HKCU (Windows-native advantage).</summary>
    public static List<ServerConfig> FromPuttyRegistry()
    {
        var result = new List<ServerConfig>();
        using var root = Registry.CurrentUser.OpenSubKey(@"Software\SimonTatham\PuTTY\Sessions");
        if (root == null) return result;

        foreach (var sessionName in root.GetSubKeyNames())
        {
            using var s = root.OpenSubKey(sessionName);
            if (s == null) continue;
            var host = s.GetValue("HostName") as string;
            if (string.IsNullOrWhiteSpace(host)) continue;

            int port = Convert.ToInt32(s.GetValue("PortNumber") ?? 22);
            if (port <= 0) port = 22;

            var keyFile = s.GetValue("PublicKeyFile") as string;

            result.Add(new ServerConfig
            {
                Name = Uri.UnescapeDataString(sessionName),
                Host = host.Trim(),
                User = s.GetValue("UserName") as string ?? "",
                Port = port,
                KeyFile = keyFile,
                AuthMethod = string.IsNullOrWhiteSpace(keyFile) ? "password" : "key_file",
                Folder = AppPaths.RootFolder
            });
        }
        return result;
    }

    /// <summary>Parses an exported PuTTY .reg file.</summary>
    public static List<ServerConfig> FromPuttyRegFile(string path)
    {
        var result = new List<ServerConfig>();
        ServerConfig? current = null;
        var sectionRx = new Regex(@"^\[HKEY_CURRENT_USER\\Software\\SimonTatham\\PuTTY\\Sessions\\(.+)\]$", RegexOptions.IgnoreCase);

        // File.ReadAllLines automatically detects UTF-16 LE/BE BOMs and falls back to UTF-8
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';')) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (current != null && !string.IsNullOrWhiteSpace(current.Host))
                    result.Add(current);
                current = null;

                var m = sectionRx.Match(line);
                if (m.Success)
                {
                    current = new ServerConfig
                    {
                        Name = Uri.UnescapeDataString(m.Groups[1].Value),
                        Port = 22,
                        Folder = AppPaths.RootFolder
                    };
                }
                continue;
            }

            if (current == null || !line.Contains('=')) continue;

            var idx = line.IndexOf('=');
            var key = line[..idx].Trim('"');
            var val = line[(idx + 1)..].Trim();

            switch (key)
            {
                case "HostName":
                    current.Host = UnescapeRegString(val).Trim();
                    break;
                case "UserName":
                    current.User = UnescapeRegString(val);
                    break;
                case "PublicKeyFile":
                    current.KeyFile = UnescapeRegString(val);
                    if (!string.IsNullOrWhiteSpace(current.KeyFile))
                        current.AuthMethod = "key_file";
                    break;
                case "PortNumber":
                    if (val.StartsWith("dword:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(val[6..], System.Globalization.NumberStyles.HexNumber, null, out var p) &&
                        p > 0)
                    {
                        current.Port = p;
                    }
                    break;
            }
        }

        if (current != null && !string.IsNullOrWhiteSpace(current.Host))
            result.Add(current);

        return result;
    }

    private static string UnescapeRegString(string raw)
    {
        if (raw.Length >= 2 && raw.StartsWith('"') && raw.EndsWith('"'))
            raw = raw[1..^1];
        return raw.Replace("\\\"", "\"").Replace("\\\\", "\\");
    }

    /// <summary>Parses a MobaXterm .mxtsessions or .mobaconf file.</summary>
    public static (List<ServerConfig> Servers, List<string> Folders) FromMobaXterm(string path)
    {
        var servers = new List<ServerConfig>();
        var folders = new List<string>();
        var folderSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentFolder = "";
        bool inBookmarksSection = false;

        foreach (var raw in ReadLinesUtf8OrLatin1(path))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var section = line.Trim('[', ']');
                if (section.StartsWith("Bookmarks", StringComparison.OrdinalIgnoreCase))
                {
                    inBookmarksSection = true;
                    currentFolder = "";
                }
                else
                {
                    inBookmarksSection = false;
                }
                continue;
            }

            if (!inBookmarksSection) continue;

            var eq = line.IndexOf('=');
            if (eq < 0) continue;

            var name = line[..eq];
            var value = line[(eq + 1)..].Trim();

            if (name.Equals("SubRep", StringComparison.OrdinalIgnoreCase))
            {
                currentFolder = value.Replace('\\', '/').Trim('/');
                if (!string.IsNullOrEmpty(currentFolder))
                {
                    // Ensure intermediate parent folders are also registered
                    var parts = currentFolder.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    var built = "";
                    foreach (var part in parts)
                    {
                        built = string.IsNullOrEmpty(built) ? part : $"{built}/{part}";
                        if (folderSet.Add(built))
                            folders.Add(built);
                    }
                }
                continue;
            }

            var fields = value.Split('%');
            if (fields.Length < 5) continue;

            var head = fields[0].Split('#');
            if (head.Length < 3) continue;

            if (head[1] != "109" && head[1] != "91") continue;

            int.TryParse(fields[2], out var port);

            servers.Add(new ServerConfig
            {
                Name = name,
                Host = fields[1].Trim(),
                Port = port <= 0 ? 22 : port,
                User = fields.Length > 3 ? fields[3] : "",
                AuthMethod = "password",
                Folder = string.IsNullOrEmpty(currentFolder) ? AppPaths.RootFolder : currentFolder
            });
        }

        return (servers, folders);
    }

    private static string[] ReadLinesUtf8OrLatin1(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            string text = strictUtf8.GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF')
                text = text[1..];
            return text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes).Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
        }
    }
}