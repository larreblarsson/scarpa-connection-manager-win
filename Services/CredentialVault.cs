using ScarpaConnectionManager.Models;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ScarpaConnectionManager.Services;

/// <summary>
/// "Remember me" for the master passphrase. The Linux build uses libsecret;
/// on Windows we use DPAPI (CurrentUser scope) so only this Windows account can read it.
/// </summary>
public static class CredentialVault
{
    private static readonly object _lock = new();
    private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("ScarpaConnectionManager.MasterVault.v1");

    private static string VaultFile => Path.Combine(AppPaths.DataDir, "master.dpapi");

    public static string? Get()
    {
        lock (_lock)
        {
            byte[]? plain = null;
            try
            {
                if (!File.Exists(VaultFile)) return null;
                byte[] blob = File.ReadAllBytes(VaultFile);

                try
                {
                    plain = ProtectedData.Unprotect(blob, AppEntropy, DataProtectionScope.CurrentUser);
                }
                catch (CryptographicException)
                {
                    // Migrate legacy blob saved with null entropy
                    plain = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
                    string migrated = Encoding.UTF8.GetString(plain);
                    if (!string.IsNullOrEmpty(migrated))
                        WriteProtectedBlob(plain);
                    return string.IsNullOrEmpty(migrated) ? null : migrated;
                }

                if (plain.Length == 0) return null;
                return Encoding.UTF8.GetString(plain);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (plain != null) CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    public static void Set(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            Clear();
            return;
        }

        lock (_lock)
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(passphrase);
            try
            {
                WriteProtectedBlob(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
    }

    public static void Clear()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(VaultFile)) File.Delete(VaultFile);
            }
            catch { }
        }
    }

    private static void WriteProtectedBlob(byte[] plainBytes)
    {
        AppPaths.EnsureDirectories();
        byte[] blob = ProtectedData.Protect(plainBytes, AppEntropy, DataProtectionScope.CurrentUser);

        string tempFile = Path.Combine(AppPaths.DataDir, $"master_{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempFile, blob);
            File.Move(tempFile, VaultFile, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            throw;
        }
    }
}