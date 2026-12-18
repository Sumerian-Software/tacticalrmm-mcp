using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using TacticalRmmMcp.Modules.Authentication.Services;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public sealed class KeyRingTests : IDisposable {
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-keyring-" + Guid.NewGuid().ToString("N"));
    private readonly string? _priorSecret = Environment.GetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName);
    private readonly string? _priorUnencrypted = Environment.GetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv);

    private IDataProtectionProvider Provider() {
        var services = new ServiceCollection();
        var builder = services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(_dir));
        Assert.Equal(DataProtectionKeyRing.Protection.Secret, DataProtectionKeyRing.ProtectKeys(builder));
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
    }

    [Fact]
    public void Keys_are_written_encrypted_and_read_back_with_the_secret() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "key-ring-secret-for-tests-0123456789abcdef");
        var sealedText = Provider().CreateProtector("p").Protect("knox:session-token");

        var keyXml = string.Concat(Directory.GetFiles(_dir, "key-*.xml").Select(File.ReadAllText));
        Assert.Contains("encryptedKey", keyXml, StringComparison.Ordinal);
        Assert.DoesNotContain("<masterKey", keyXml, StringComparison.Ordinal);
        Assert.Equal("knox:session-token", Provider().CreateProtector("p").Unprotect(sealedText));
    }

    [Fact]
    public void A_different_secret_cannot_read_the_key_ring() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "key-ring-secret-for-tests-0123456789abcdef");
        var sealedText = Provider().CreateProtector("p").Protect("knox:session-token");

        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "some-other-secret-for-tests-0123456789abcd");
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => Provider().CreateProtector("p").Unprotect(sealedText));
    }

    [Fact]
    public void Short_secrets_are_refused() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "too-short");
        Assert.Throws<InvalidOperationException>(() => DataProtectionKeyRing.LoadSecretKey());
    }

    [Fact]
    public void Http_mode_refuses_an_unencrypted_key_ring_unless_opted_out() {
        if (OperatingSystem.IsWindows()) {
            return;
        }
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, null);
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv, null);
        Assert.Contains(DataProtectionKeyRing.SecretEnvName,
            Assert.Throws<InvalidOperationException>(DataProtectionKeyRing.EnsureProtectedForServer).Message, StringComparison.Ordinal);

        Environment.SetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv, "1");
        DataProtectionKeyRing.EnsureProtectedForServer();
    }

    public void Dispose() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, _priorSecret);
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv, _priorUnencrypted);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
