using System.Security.Cryptography;
using System.Text;
using STool.Core.Configuration;

namespace STool.Core.Security;

public enum SecretUnprotectStatus
{
    Ok,
    Empty,
    Plaintext,
    KeyMissing,
    Corrupted
}

public readonly record struct SecretUnprotectResult(
    string Value,
    SecretUnprotectStatus Status,
    string? WarningMessage = null)
{
    public bool IsSuccess => Status is SecretUnprotectStatus.Ok or SecretUnprotectStatus.Empty or SecretUnprotectStatus.Plaintext;
}

public sealed class PortableSecretProtector
{
    private const string Prefix = "enc:v1:";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private readonly PortablePaths _paths;
    private readonly object _keyLock = new();
    private byte[]? _cachedKey;

    public PortableSecretProtector(PortablePaths paths)
    {
        _paths = paths;
    }

    public static bool IsEncryptedValue(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        if (IsEncryptedValue(plaintext))
        {
            return plaintext;
        }

        var key = EnsureKey();
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[TagLength];

        using (var aes = new AesGcm(key, TagLength))
        {
            aes.Encrypt(nonce, plainBytes, ciphertext, tag);
        }

        var payload = new byte[NonceLength + TagLength + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, NonceLength);
        Buffer.BlockCopy(tag, 0, payload, NonceLength, TagLength);
        Buffer.BlockCopy(ciphertext, 0, payload, NonceLength + TagLength, ciphertext.Length);

        return Prefix + Convert.ToBase64String(payload);
    }

    public SecretUnprotectResult Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return new SecretUnprotectResult(string.Empty, SecretUnprotectStatus.Empty);
        }

        if (!IsEncryptedValue(stored))
        {
            return new SecretUnprotectResult(stored, SecretUnprotectStatus.Plaintext);
        }

        var key = TryLoadExistingKey();
        if (key is null)
        {
            return new SecretUnprotectResult(
                string.Empty,
                SecretUnprotectStatus.KeyMissing,
                "缺少 secure.key，请恢复密钥或重填 API Key");
        }

        try
        {
            var payload = Convert.FromBase64String(stored[Prefix.Length..]);
            if (payload.Length < NonceLength + TagLength)
            {
                return new SecretUnprotectResult(
                    string.Empty,
                    SecretUnprotectStatus.Corrupted,
                    "凭据密文格式损坏，已保留原值。");
            }

            var nonce = payload.AsSpan(0, NonceLength);
            var tag = payload.AsSpan(NonceLength, TagLength);
            var ciphertext = payload.AsSpan(NonceLength + TagLength);
            var plaintext = new byte[ciphertext.Length];

            using (var aes = new AesGcm(key, TagLength))
            {
                aes.Decrypt(nonce, ciphertext, tag, plaintext);
            }

            return new SecretUnprotectResult(Encoding.UTF8.GetString(plaintext), SecretUnprotectStatus.Ok);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return new SecretUnprotectResult(
                string.Empty,
                SecretUnprotectStatus.Corrupted,
                "无法使用当前 Data/secure.key 解密凭据，已保留原值。");
        }
    }

    private byte[]? TryLoadExistingKey()
    {
        lock (_keyLock)
        {
            if (_cachedKey is not null)
            {
                return _cachedKey;
            }

            try
            {
                if (!File.Exists(_paths.SecureKeyPath))
                {
                    return null;
                }

                var key = File.ReadAllBytes(_paths.SecureKeyPath);
                if (key.Length != KeyLength)
                {
                    return null;
                }

                _cachedKey = key;
                return _cachedKey;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private byte[] EnsureKey()
    {
        lock (_keyLock)
        {
            var existing = TryLoadExistingKey();
            if (existing is not null)
            {
                return existing;
            }

            Directory.CreateDirectory(_paths.DataDirectory);
            var key = RandomNumberGenerator.GetBytes(KeyLength);
            var tmpPath = _paths.SecureKeyPath + ".tmp";
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(key, 0, key.Length);
                fs.Flush(true);
            }

            if (File.Exists(_paths.SecureKeyPath))
            {
                var backupPath = _paths.SecureKeyPath + ".bak";
                File.Replace(tmpPath, _paths.SecureKeyPath, backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmpPath, _paths.SecureKeyPath);
            }

            _cachedKey = key;
            return key;
        }
    }
}
