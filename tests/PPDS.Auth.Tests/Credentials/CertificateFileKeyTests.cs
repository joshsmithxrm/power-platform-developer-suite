using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using FluentAssertions;
using PPDS.Auth.Credentials;
using Xunit;

namespace PPDS.Auth.Tests.Credentials;

/// <summary>
/// A certificate file is used from the file: its private key goes to no key store and no certificate store.
/// </summary>
public sealed class CertificateFileKeyTests : IDisposable
{
    private const string Password = "throwaway";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ppds-test-{Guid.NewGuid():N}.pfx");
    private readonly string _thumbprint;
    private CertificateFileCredentialProvider? _toClose;
    private bool _signed;

    public CertificateFileKeyTests()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=ppds-test-throwaway", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _thumbprint = certificate.Thumbprint;
        File.WriteAllBytes(_path, certificate.Export(X509ContentType.Pfx, Password));
    }

    public void Dispose()
    {
        File.Delete(_path);

        // Only a failing test leaves the certificate here.
        using var store = OpenPersonalStore(OpenFlags.ReadWrite);
        foreach (var certificate in store.Certificates.Find(X509FindType.FindByThumbprint, _thumbprint, validOnly: false))
            store.Remove(certificate);
    }

    [Fact]
    public void Certificate_SignsWithAKeyThatIsOnlyInMemory()
    {
        using var provider = NewProvider();

        AssertSigns(provider.GetCertificate());
        AssertKeyIsOnlyInMemory(provider.GetCertificate());
    }

    [Fact]
    public async Task Connecting_AddsNothingToTheCertificateStore()
    {
        // Nothing listens on this port, so the real client gets the certificate and then fails to connect.
        using var provider = NewProvider();

        var connect = () => provider.CreateServiceClientAsync("https://localhost:1");

        await connect.Should().ThrowAsync<AuthenticationException>();
        using var store = OpenPersonalStore(OpenFlags.ReadOnly);
        store.Certificates.Find(X509FindType.FindByThumbprint, _thumbprint, validOnly: false).Should().BeEmpty();
    }

    [Fact]
    public async Task Client_StillSignsAfterTheProviderIsClosed()
    {
        // The client signs again each time it renews its token, which can be long after the provider is closed.
        var provider = new CertificateFileCredentialProvider("app-id", _path, Password, "tenant-id")
        {
            ConnectClient = (certificate, _) =>
            {
                _toClose!.Dispose();
                AssertSigns(certificate);
                _signed = true;
                throw new InvalidOperationException("No client is needed.");
            }
        };
        _toClose = provider;
        provider.GetCertificate();

        var connect = () => provider.CreateServiceClientAsync("https://example.crm.dynamics.com");

        await connect.Should().ThrowAsync<AuthenticationException>();
        _signed.Should().BeTrue();
    }

    private CertificateFileCredentialProvider NewProvider() => new("app-id", _path, Password, "tenant-id");

    private static X509Store OpenPersonalStore(OpenFlags flags)
    {
        var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(flags);
        return store;
    }

    private static void AssertSigns(X509Certificate2 certificate)
    {
        using var key = certificate.GetRSAPrivateKey()!;
        byte[] data = [1, 2, 3];
        var signature = key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);

        using var publicKey = certificate.GetRSAPublicKey()!;
        publicKey.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss).Should().BeTrue();
    }

    private static void AssertKeyIsOnlyInMemory(X509Certificate2 certificate)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var key = certificate.GetRSAPrivateKey()!;
        key.Should().BeOfType<RSACng>().Which.Key.IsEphemeral.Should().BeTrue("Windows writes any other key to a file");
    }
}
