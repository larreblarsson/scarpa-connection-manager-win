using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ScarpaConnectionManager.Models;

namespace ScarpaConnectionManager.Services;

/// <summary>
/// Replaces the Linux build's "gpg --symmetric --cipher-algo AES256" store with a
/// pure-.NET AES-256-GCM container so no external binaries are needed on Windows.
///
/// File layout:  MAGIC(6) | ver(1) | salt(16) | nonce(12) | tag(16) | ciphertext
/// </summary>
public static class CryptoStore
{
    private static readonly object _vaultLock = new();
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("SCARPA");
    private const byte Version = 1;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int LegacyExportIterations = 100_000;
    public const int Pbkdf2Iterations = 260_000;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static byte[] GenerateSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    public static string HashPassphrase(string passphrase, byte[] salt)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        byte[] passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        byte[]? hash = null;
        try
        {
            hash = DeriveKey(passphraseBytes, salt, Pbkdf2Iterations);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
            if (hash is not null) CryptographicOperations.ZeroMemory(hash);
        }
    }

    private static byte[] DeriveKey(byte[] passphraseBytes, byte[] salt, int iterations = Pbkdf2Iterations)
    {
        return Rfc2898DeriveBytes.Pbkdf2(passphraseBytes, salt, iterations, HashAlgorithmName.SHA256, 32);
    }

    private static void NormalizeServers(IEnumerable<ServerConfig> servers)
    {
        foreach (var s in servers)
        {
            if (string.IsNullOrWhiteSpace(s.Folder)) s.Folder = AppPaths.RootFolder;
            s.PortForwards ??= new List<PortForward>();
            s.AutoSequence ??= new List<SequenceStep>();
        }
    }

    private static T WithSecretUtf8Bytes<T>(SecureString secret, Func<byte[], T> action)
    {
        ArgumentNullException.ThrowIfNull(secret);

        IntPtr bstr = IntPtr.Zero;
        char[]? chars = null;
        byte[]? utf8Bytes = null;
        try
        {
            bstr = Marshal.SecureStringToBSTR(secret);
            int length = secret.Length;
            chars = new char[length];
            Marshal.Copy(bstr, chars, 0, length);

            utf8Bytes = Encoding.UTF8.GetBytes(chars);
            return action(utf8Bytes);
        }
        finally
        {
            if (utf8Bytes is not null)
                CryptographicOperations.ZeroMemory(utf8Bytes);
            if (chars is not null)
                Array.Clear(chars);
            if (bstr != IntPtr.Zero)
                Marshal.ZeroFreeBSTR(bstr);
        }
    }

    public static List<ServerConfig> Load(SecureString passphrase)
    {
        return WithSecretUtf8Bytes(passphrase, LoadFromBytes);
    }

    public static List<ServerConfig> Load(string passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        byte[] passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            return LoadFromBytes(passphraseBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
        }
    }

    private static List<ServerConfig> LoadFromBytes(byte[] passphraseBytes)
    {
        lock (_vaultLock)
        {
            var path = AppPaths.ServerFile;
            if (!File.Exists(path)) return new List<ServerConfig>();

            var raw = File.ReadAllBytes(path);
            if (raw.Length < Magic.Length + 1 + SaltSize + NonceSize + TagSize)
                throw new InvalidDataException("Server file is corrupted (too short).");
            for (var i = 0; i < Magic.Length; i++)
                if (raw[i] != Magic[i]) throw new InvalidDataException("Server file is not a Scarpa vault.");

            byte version = raw[Magic.Length];
            if (version != Version)
                throw new InvalidDataException($"Unsupported Scarpa vault version: {version}.");

            var offset = Magic.Length + 1;
            var salt = raw.AsSpan(offset, SaltSize).ToArray(); offset += SaltSize;
            var nonce = raw.AsSpan(offset, NonceSize).ToArray(); offset += NonceSize;
            var tag = raw.AsSpan(offset, TagSize).ToArray(); offset += TagSize;
            var cipher = raw.AsSpan(offset).ToArray();

            var plain = new byte[cipher.Length];
            byte[]? key = null;
            try
            {
                key = DeriveKey(passphraseBytes, salt);
                using var aes = new AesGcm(key, TagSize);
                aes.Decrypt(nonce, cipher, tag, plain);

                var list = JsonSerializer.Deserialize<List<ServerConfig>>(Encoding.UTF8.GetString(plain))
                           ?? new List<ServerConfig>();
                NormalizeServers(list);
                return list;
            }
            catch (CryptographicException)
            {
                throw new UnauthorizedAccessException("Incorrect master passphrase.");
            }
            finally
            {
                if (key is not null)
                    CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    public static void Save(IEnumerable<ServerConfig> servers, SecureString passphrase)
    {
        WithSecretUtf8Bytes(passphrase, bytes =>
        {
            SaveWithBytes(servers, bytes);
            return true;
        });
    }

    public static void Save(IEnumerable<ServerConfig> servers, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        byte[] passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            SaveWithBytes(servers, passphraseBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
        }
    }

    private static void SaveWithBytes(IEnumerable<ServerConfig> servers, byte[] passphraseBytes)
    {
        lock (_vaultLock)
        {
            AppPaths.EnsureDirectories();
            var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(servers, JsonOpts));
            var salt = GenerateSalt();
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var cipher = new byte[plain.Length];
            var tag = new byte[TagSize];
            byte[]? key = null;
            string tmp = Path.Combine(AppPaths.DataDir, $"servers_{Guid.NewGuid():N}.tmp");

            try
            {
                key = DeriveKey(passphraseBytes, salt);
                using (var aes = new AesGcm(key, TagSize))
                    aes.Encrypt(nonce, plain, cipher, tag);

                using var ms = new MemoryStream();
                ms.Write(Magic);
                ms.WriteByte(Version);
                ms.Write(salt);
                ms.Write(nonce);
                ms.Write(tag);
                ms.Write(cipher);

                File.WriteAllBytes(tmp, ms.ToArray());
                File.Move(tmp, AppPaths.ServerFile, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
            finally
            {
                if (key is not null)
                    CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    /// <summary>Plain-text JSON export (used by the Export menu, mirrors the Linux export).</summary>
    public static void ExportPlain(IEnumerable<ServerConfig> servers, string path)
    {
        var root = new ScarpaExportRoot { Servers = servers.ToList() };

        // Ensure the Windows export matches the Linux snake_case format
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        File.WriteAllText(path, JsonSerializer.Serialize(root, opts));
    }

    public static ScarpaExportRoot ImportPlain(string path)
    {
        var json = File.ReadAllText(path);
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
        };

        try
        {
            var root = JsonSerializer.Deserialize<ScarpaExportRoot>(json, opts) ?? new ScarpaExportRoot();
            root.Servers ??= new List<ServerConfig>();
            NormalizeServers(root.Servers);
            return root;
        }
        catch (JsonException originalException)
        {
            try
            {
                // Fallback for raw arrays
                var list = JsonSerializer.Deserialize<List<ServerConfig>>(json, opts) ?? new List<ServerConfig>();
                NormalizeServers(list);
                return new ScarpaExportRoot { Servers = list };
            }
            catch
            {
                throw originalException;
            }
        }
    }

    // --- EXPORT / IMPORT METHODS ---

    public static void ExportClearText(List<ServerConfig> servers, string filePath)
    {
        string json = JsonSerializer.Serialize(servers, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(filePath, json);
    }

    public static List<ServerConfig> ImportClearText(string filePath)
    {
        string json = File.ReadAllText(filePath);
        var list = JsonSerializer.Deserialize<List<ServerConfig>>(json) ?? new List<ServerConfig>();
        NormalizeServers(list);
        return list;
    }

    public static void ExportEncrypted(List<ServerConfig> servers, string filePath, string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        string json = JsonSerializer.Serialize(servers);

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] passphraseBytes = Encoding.UTF8.GetBytes(password);
        byte[]? key = null;

        try
        {
            key = DeriveKey(passphraseBytes, salt, LegacyExportIterations);
            using var aes = Aes.Create();
            aes.Key = key;
            aes.GenerateIV();

            using var encryptor = aes.CreateEncryptor();
            using var ms = new MemoryStream();

            // Write Salt and IV to the beginning of the file so we can read them during import
            ms.Write(salt, 0, salt.Length);
            ms.Write(aes.IV, 0, aes.IV.Length);

            using (var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write))
            using (var sw = new StreamWriter(cs))
            {
                sw.Write(json);
            }

            File.WriteAllBytes(filePath, ms.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    public static List<ServerConfig> ImportEncrypted(string filePath, string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        byte[] encryptedBytes = File.ReadAllBytes(filePath);
        if (encryptedBytes.Length < 32)
            throw new InvalidDataException("Encrypted backup file is corrupted (too short).");

        using var ms = new MemoryStream(encryptedBytes);

        // Extract the Salt and IV from the beginning of the file
        byte[] salt = new byte[16];
        ms.ReadExactly(salt, 0, salt.Length);

        byte[] iv = new byte[16];
        ms.ReadExactly(iv, 0, iv.Length);

        byte[] passphraseBytes = Encoding.UTF8.GetBytes(password);
        byte[]? key = null;
        try
        {
            key = DeriveKey(passphraseBytes, salt, LegacyExportIterations);
            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = iv;

            using var decryptor = aes.CreateDecryptor();
            using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);
            using var sr = new StreamReader(cs);

            string decryptedJson = sr.ReadToEnd();
            var list = JsonSerializer.Deserialize<List<ServerConfig>>(decryptedJson) ?? new List<ServerConfig>();
            NormalizeServers(list);
            return list;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            throw new UnauthorizedAccessException("Incorrect password or corrupted backup file.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
}