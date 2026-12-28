using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.PowerPlatform.Dataverse.Client;
using PPDS.Auth.Cloud;
using PPDS.Auth.Profiles;
using PPDS.Internal;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Provides authentication using a certificate file (PFX/P12).
/// </summary>
public sealed class CertificateFileCredentialProvider : ICredentialProvider
{
    private readonly string _applicationId;
    private readonly string _certificatePath;
    private readonly string? _certificatePassword;
    private readonly string _tenantId;
    private readonly CloudEnvironment _cloud;

    private X509Certificate2? _certificate;
    private DateTimeOffset? _tokenExpiresAt;
    private bool _disposed;

    /// <inheritdoc />
    public AuthMethod AuthMethod => AuthMethod.CertificateFile;

    /// <inheritdoc />
    public string? Identity => _applicationId;

    /// <inheritdoc />
    public DateTimeOffset? TokenExpiresAt => _tokenExpiresAt;

    /// <inheritdoc />
    public string? TenantId => _tenantId;

    /// <inheritdoc />
    public string? ObjectId => null; // Service principals don't have a user OID

    /// <inheritdoc />
    public string? HomeAccountId => null; // Service principals don't use MSAL user cache

    /// <inheritdoc />
    public string? AccessToken => null; // The Dataverse client gets the token itself

    /// <inheritdoc />
    public System.Security.Claims.ClaimsPrincipal? IdTokenClaims => null;

    /// <summary>
    /// Creates a new certificate file credential provider.
    /// </summary>
    /// <param name="applicationId">The application (client) ID.</param>
    /// <param name="certificatePath">Path to the certificate file (PFX/P12).</param>
    /// <param name="certificatePassword">Password for the certificate file (optional).</param>
    /// <param name="tenantId">The tenant ID.</param>
    /// <param name="cloud">The cloud environment.</param>
    public CertificateFileCredentialProvider(
        string applicationId,
        string certificatePath,
        string? certificatePassword,
        string tenantId,
        CloudEnvironment cloud = CloudEnvironment.Public)
    {
        if (string.IsNullOrWhiteSpace(applicationId))
            throw new ArgumentException("ApplicationId is required and cannot be empty.", nameof(applicationId));
        if (string.IsNullOrWhiteSpace(certificatePath))
            throw new ArgumentException("CertificatePath is required and cannot be empty.", nameof(certificatePath));
        if (string.IsNullOrWhiteSpace(tenantId))
            throw new ArgumentException("TenantId is required and cannot be empty.", nameof(tenantId));

        ConnectClient = Connect;
        _applicationId = applicationId;
        _certificatePath = certificatePath;
        _certificatePassword = certificatePassword;
        _tenantId = tenantId;
        _cloud = cloud;
    }

    /// <summary>
    /// Creates a provider from an auth profile and credential from secure store.
    /// </summary>
    /// <param name="profile">The auth profile.</param>
    /// <param name="credential">The credential containing the certificate password.</param>
    /// <returns>A new provider instance.</returns>
    public static CertificateFileCredentialProvider FromProfile(AuthProfile profile, StoredCredential? credential)
    {
        if (profile.AuthMethod != AuthMethod.CertificateFile)
            throw new ArgumentException($"Profile auth method must be CertificateFile, got {profile.AuthMethod}", nameof(profile));

        if (string.IsNullOrWhiteSpace(profile.ApplicationId))
            throw new ArgumentException("Profile ApplicationId is required", nameof(profile));

        if (string.IsNullOrWhiteSpace(profile.CertificatePath))
            throw new ArgumentException("Profile CertificatePath is required", nameof(profile));

        if (string.IsNullOrWhiteSpace(profile.TenantId))
            throw new ArgumentException("Profile TenantId is required", nameof(profile));

        // Certificate password is optional - use from credential if available
        var password = credential?.CertificatePassword;

        return new CertificateFileCredentialProvider(
            profile.ApplicationId,
            profile.CertificatePath,
            password,
            profile.TenantId,
            profile.Cloud);
    }

    /// <summary>
    /// Creates a provider from an auth profile with explicit certificate password.
    /// </summary>
    /// <param name="profile">The auth profile.</param>
    /// <param name="certificatePassword">The certificate password (optional).</param>
    /// <returns>A new provider instance.</returns>
    public static CertificateFileCredentialProvider FromProfileWithPassword(AuthProfile profile, string? certificatePassword)
    {
        if (profile.AuthMethod != AuthMethod.CertificateFile)
            throw new ArgumentException($"Profile auth method must be CertificateFile, got {profile.AuthMethod}", nameof(profile));

        if (string.IsNullOrWhiteSpace(profile.ApplicationId))
            throw new ArgumentException("Profile ApplicationId is required", nameof(profile));

        if (string.IsNullOrWhiteSpace(profile.CertificatePath))
            throw new ArgumentException("Profile CertificatePath is required", nameof(profile));

        if (string.IsNullOrWhiteSpace(profile.TenantId))
            throw new ArgumentException("Profile TenantId is required", nameof(profile));

        return new CertificateFileCredentialProvider(
            profile.ApplicationId,
            profile.CertificatePath,
            certificatePassword,
            profile.TenantId,
            profile.Cloud);
    }

    /// <inheritdoc />
    public Task<ServiceClient> CreateServiceClientAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default,
        bool forceInteractive = false) // Ignored for service principals
    {
        if (string.IsNullOrWhiteSpace(environmentUrl))
            throw new ArgumentNullException(nameof(environmentUrl));

        // Normalize URL
        environmentUrl = EnvironmentAddress.Secure(environmentUrl).TrimEnd('/');

        // The client signs with the certificate again whenever it renews its token, and its clones share it. They can
        // outlive this provider, so the client gets a certificate of its own that Dispose does not close.
        var certificate = CertificateFile.Load(_certificatePath, _certificatePassword);

        ServiceClient client;
        try
        {
            client = ConnectClient(certificate, new Uri(environmentUrl));
        }
        catch (Exception ex)
        {
            certificate.Dispose();
            throw new AuthenticationException(
                $"Failed to create ServiceClient: {SensitiveValueRedactor.Redact(ex.Message)}", ex);
        }

        if (!client.IsReady)
        {
            // Dispose client regardless of whether redaction succeeds — Redact may throw on
            // pathological input and we must not leak the underlying HTTP handler. CodeQL 1018.
            string error;
            try
            {
                error = SensitiveValueRedactor.Redact(client.LastError) ?? "Unknown error";
            }
            finally
            {
                client.Dispose();
                certificate.Dispose();
            }
            throw new AuthenticationException($"Failed to connect to Dataverse: {error}");
        }

        // Estimate token expiration (typically 1 hour for client credentials)
        _tokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1);

        return Task.FromResult(client);
    }

    /// <summary>Connects a client that signs in with the certificate it is given. Tests replace it.</summary>
    internal Func<X509Certificate2, Uri, ServiceClient> ConnectClient { get; init; }

    // A client that is not a unique instance can get the connection of another environment from the client library's cache.
    private ServiceClient Connect(X509Certificate2 certificate, Uri environmentUrl) => new(
        certificate,
        StoreName.My,
        certificate.Thumbprint,
        environmentUrl,
        useUniqueInstance: true,
        orgDetail: null,
        clientId: _applicationId,
        redirectUri: null);

    /// <summary>Returns the certificate from the file. This provider disposes it.</summary>
    internal X509Certificate2 GetCertificate() =>
        _certificate ??= CertificateFile.Load(_certificatePath, _certificatePassword);

    /// <inheritdoc />
    public Task<CachedTokenInfo?> GetCachedTokenInfoAsync(
        string environmentUrl,
        CancellationToken cancellationToken = default)
    {
        // The Dataverse client gets the token itself, so its MSAL cache is out of reach.
        // Return estimated expiry if we've authenticated, otherwise null.
        if (_tokenExpiresAt.HasValue)
        {
            return Task.FromResult<CachedTokenInfo?>(
                CachedTokenInfo.Create(_tokenExpiresAt.Value, _applicationId));
        }

        return Task.FromResult<CachedTokenInfo?>(null);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        _certificate?.Dispose();
        _disposed = true;
    }
}
