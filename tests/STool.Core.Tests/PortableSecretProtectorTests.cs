using STool.Core.Configuration;
using STool.Core.Security;
using Xunit;

namespace STool.Core.Tests;

public sealed class PortableSecretProtectorTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "STool_Crypto_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ProtectAndUnprotect_RoundtripsAesGcm()
    {
        var paths = new PortablePaths(_tempRoot);
        var protector = new PortableSecretProtector(paths);

        var secret = "sk-test-secret-key-987654321";
        var encrypted = protector.Protect(secret);

        Assert.True(PortableSecretProtector.IsEncryptedValue(encrypted));
        Assert.DoesNotContain(secret, encrypted, StringComparison.Ordinal);
        Assert.True(File.Exists(paths.SecureKeyPath));

        var freshInstance = new PortableSecretProtector(paths);
        var result = freshInstance.Unprotect(encrypted);

        Assert.Equal(SecretUnprotectStatus.Ok, result.Status);
        Assert.Equal(secret, result.Value);
    }

    [Fact]
    public void Unprotect_MissingSecureKey_WarnsWithoutCreatingOrWipingKey()
    {
        var paths = new PortablePaths(_tempRoot);
        var protector = new PortableSecretProtector(paths);
        var encrypted = protector.Protect("sk-keep-me-safe");

        File.Delete(paths.SecureKeyPath);

        var freshInstance = new PortableSecretProtector(paths);
        var result = freshInstance.Unprotect(encrypted);

        Assert.Equal(SecretUnprotectStatus.KeyMissing, result.Status);
        Assert.False(result.IsSuccess);
        Assert.False(File.Exists(paths.SecureKeyPath));
        Assert.NotNull(result.WarningMessage);
    }

    [Fact]
    public void Unprotect_TamperedCiphertext_ReturnsCorrupted()
    {
        var paths = new PortablePaths(_tempRoot);
        var protector = new PortableSecretProtector(paths);
        var encrypted = protector.Protect("sk-original");
        var tampered = encrypted[..^4] + "AAAA";

        var result = protector.Unprotect(tampered);

        Assert.Equal(SecretUnprotectStatus.Corrupted, result.Status);
        Assert.False(result.IsSuccess);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }
}
