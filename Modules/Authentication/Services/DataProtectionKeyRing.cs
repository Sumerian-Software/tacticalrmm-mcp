using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using TacticalRmmMcp.Modules.Common.Security;

namespace TacticalRmmMcp.Modules.Authentication.Services;

/// <summary>Optionally encrypts the DataProtection key ring with a certificate (TRMM_DPKEY_CERT_FILE, a PFX).</summary>
internal static class DataProtectionKeyRing {
    internal const string CertFileEnv = "TRMM_DPKEY_CERT_FILE";
    internal const string CertPasswordEnv = "TRMM_DPKEY_CERT_PASSWORD";

    internal static X509Certificate2? LoadCertificate() {
        var path = Environment.GetEnvironmentVariable(CertFileEnv);
        if (string.IsNullOrWhiteSpace(path)) {
            return null;
        }
        try {
            return X509CertificateLoader.LoadPkcs12FromFile(path, SecretEnv.Get(CertPasswordEnv));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) {
            throw new InvalidOperationException($"Failed to load the key-ring certificate from {CertFileEnv} at '{path}'.", ex);
        }
    }

    internal static IDataProtectionBuilder ProtectKeys(this IDataProtectionBuilder builder, X509Certificate2? certificate) =>
        certificate is null ? builder : builder.ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificate);
}
