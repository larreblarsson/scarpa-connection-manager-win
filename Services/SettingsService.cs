using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ScarpaConnectionManager.Models;

namespace ScarpaConnectionManager.Services;

public static class SettingsService
{
    private static readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new SecureStringDpapiConverter() }
    };

    public static AppSettings Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(AppPaths.SettingsFile))
                {
                    string json = File.ReadAllText(AppPaths.SettingsFile);
                    return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                }
            }
            catch { /* corrupt settings must never block startup */ }
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_lock)
        {
            AppPaths.EnsureDirectories();
            string json = JsonSerializer.Serialize(settings, JsonOptions);

            string tempFile = Path.Combine(AppPaths.DataDir, $"settings_{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tempFile, json);
                File.Move(tempFile, AppPaths.SettingsFile, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                throw;
            }
        }
    }
}

/// <summary>
/// Custom JSON Converter that encrypts SecureString at rest using Windows DPAPI (Current User Scope).
/// </summary>
public class SecureStringDpapiConverter : JsonConverter<SecureString>
{
    public override SecureString? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;

        string? base64Encrypted = reader.GetString();
        if (string.IsNullOrEmpty(base64Encrypted)) return null;

        byte[]? decryptedBytes = null;
        char[]? chars = null;
        try
        {
            byte[] encryptedBytes = Convert.FromBase64String(base64Encrypted);

            // Decrypt using the current Windows user's master key
            decryptedBytes = ProtectedData.Unprotect(encryptedBytes, null, DataProtectionScope.CurrentUser);

            int charCount = Encoding.UTF8.GetCharCount(decryptedBytes);
            chars = new char[charCount];
            Encoding.UTF8.GetChars(decryptedBytes, chars);

            var secureString = new SecureString();
            for (int i = 0; i < chars.Length; i++)
            {
                secureString.AppendChar(chars[i]);
            }
            secureString.MakeReadOnly();
            return secureString;
        }
        catch
        {
            // Failsafe: If decryption fails (e.g., copied to another PC or user profile), return null
            return null;
        }
        finally
        {
            if (decryptedBytes != null) CryptographicOperations.ZeroMemory(decryptedBytes);
            if (chars != null) Array.Clear(chars);
        }
    }

    public override void Write(Utf8JsonWriter writer, SecureString value, JsonSerializerOptions options)
    {
        if (value == null || value.Length == 0)
        {
            writer.WriteStringValue(string.Empty);
            return;
        }

        IntPtr bstr = IntPtr.Zero;
        char[]? chars = null;
        byte[]? plainBytes = null;
        try
        {
            bstr = Marshal.SecureStringToBSTR(value);
            int length = value.Length;
            chars = new char[length];
            Marshal.Copy(bstr, chars, 0, length);

            plainBytes = Encoding.UTF8.GetBytes(chars);

            // Encrypt using the current Windows user's master key
            byte[] encryptedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);

            writer.WriteStringValue(Convert.ToBase64String(encryptedBytes));
        }
        finally
        {
            if (plainBytes != null) CryptographicOperations.ZeroMemory(plainBytes);
            if (chars != null) Array.Clear(chars);
            if (bstr != IntPtr.Zero) Marshal.ZeroFreeBSTR(bstr);
        }
    }
}