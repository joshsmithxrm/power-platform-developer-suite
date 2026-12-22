using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using PPDS.Internal;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Loads a certificate and its private key from a PFX/P12 file.
/// </summary>
internal static class CertificateFile
{
    /// <summary>
    /// Loads the certificate without keeping its private key anywhere but in the file. The caller owns the result.
    /// </summary>
    /// <exception cref="AuthenticationException">The file is missing, cannot be read, or has no private key.</exception>
    internal static X509Certificate2 Load(string path, string? password)
    {
        if (!File.Exists(path))
            throw new AuthenticationException($"Certificate file not found: {path}");

        // Windows writes the key to a file of its own unless the key is ephemeral, and leaves that file behind
        // when the process is killed. macOS does not support ephemeral keys; Linux keeps the key in memory anyway.
        var flags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.EphemeralKeySet
            : X509KeyStorageFlags.DefaultKeySet;

        X509Certificate2? certificate = null;
        try
        {
#if NET9_0_OR_GREATER
            // The X509Certificate2 constructors that load a file are obsolete from .NET 9.
            certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password, flags);
#else
            certificate = new X509Certificate2(path, string.IsNullOrEmpty(password) ? null : password, flags);
#endif
            if (!certificate.HasPrivateKey)
                throw new AuthenticationException("Certificate does not contain a private key.");

            return certificate;
        }
        catch (Exception ex)
        {
            certificate?.Dispose();
            if (ex is AuthenticationException)
                throw;

            throw new AuthenticationException(
                $"Failed to load certificate: {SensitiveValueRedactor.Redact(ex.Message)}", ex);
        }
    }
}
