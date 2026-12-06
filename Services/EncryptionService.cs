using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ScarpaConnectionManager.Services;

public static class EncryptionService
{
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = SaltSize + NonceSize + TagSize;
    private const int Iterations = 600_000;

    private static byte[] DeriveKey(string masterPassword, ReadOnlySpan<byte> salt)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(masterPassword);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, Iterations, HashAlgorithmName.SHA256, 32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    public static byte[] Encrypt(string plainText, string masterPassword)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        ArgumentNullException.ThrowIfNull(masterPassword);

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[] output = new byte[HeaderSize + plainBytes.Length];

        Span<byte> salt = output.AsSpan(0, SaltSize);
        Span<byte> nonce = output.AsSpan(SaltSize, NonceSize);
        Span<byte> tag = output.AsSpan(SaltSize + NonceSize, TagSize);
        Span<byte> cipherBytes = output.AsSpan(HeaderSize);

        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);

        byte[]? key = null;
        try
        {
            key = DeriveKey(masterPassword, salt);
            using var aesGcm = new AesGcm(key, TagSize);
            aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);
            return output;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public static string Decrypt(byte[] encryptedData, string masterPassword)
    {
        ArgumentNullException.ThrowIfNull(encryptedData);
        ArgumentNullException.ThrowIfNull(masterPassword);

        if (encryptedData.Length < HeaderSize)
            throw new InvalidDataException("Encrypted data is corrupted (too short).");

        ReadOnlySpan<byte> salt = encryptedData.AsSpan(0, SaltSize);
        ReadOnlySpan<byte> nonce = encryptedData.AsSpan(SaltSize, NonceSize);
        ReadOnlySpan<byte> tag = encryptedData.AsSpan(SaltSize + NonceSize, TagSize);
        ReadOnlySpan<byte> cipherBytes = encryptedData.AsSpan(HeaderSize);

        byte[] plainBytes = new byte[cipherBytes.Length];
        byte[]? key = null;
        try
        {
            key = DeriveKey(masterPassword, salt);
            using var aesGcm = new AesGcm(key, TagSize);
            aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (CryptographicException ex)
        {
            throw new UnauthorizedAccessException("Incorrect master password or corrupted data.", ex);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }
}