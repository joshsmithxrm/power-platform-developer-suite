// This file is PPDS-authored (not vendored). It replaces the upstream
// GitCredentialManager.CredentialStore factory with a minimal, dependency-free
// dispatcher for the three OS backends vendored in this directory.
using System;
using PPDS.Auth.Internal.CredentialStore.Linux;
using PPDS.Auth.Internal.CredentialStore.MacOS;
using PPDS.Auth.Internal.CredentialStore.Windows;

namespace PPDS.Auth.Internal.CredentialStore
{
    internal static class CredentialManager
    {
        /// <summary>
        /// Creates an <see cref="ICredentialStore"/> appropriate for the current OS.
        /// Mirrors the public surface of Devlooped.CredentialManager's CredentialManager.Create(...).
        /// On Linux, the plaintext store is used when <paramref name="allowPlaintextFallback"/>
        /// is <c>true</c> and <c>GCM_CREDENTIAL_STORE=plaintext</c> is set. <c>NativeCredentialStore</c>
        /// sets that variable itself when its caller passes the flag, so for its callers the
        /// flag alone is enough. The variable alone never activates plaintext.
        /// </summary>
        /// <param name="namespace">Credential namespace (used as prefix for service names).</param>
        /// <param name="allowPlaintextFallback">
        /// Caller opt-in for Linux plaintext fallback. Takes effect only when
        /// <c>GCM_CREDENTIAL_STORE=plaintext</c> is set, which <c>NativeCredentialStore</c> does.
        /// </param>
        public static ICredentialStore Create(string @namespace, bool allowPlaintextFallback = false)
        {
            EnsureArgument.NotNullOrWhiteSpace(@namespace, nameof(@namespace));

            if (PlatformUtils.IsWindows())
            {
                return new WindowsCredentialManager(@namespace);
            }

            if (PlatformUtils.IsMacOS())
            {
                return new MacOSKeychain(@namespace);
            }

            if (PlatformUtils.IsLinux())
            {
                var backend = Environment.GetEnvironmentVariable("GCM_CREDENTIAL_STORE");
                bool envRequests = string.Equals(backend, "plaintext", StringComparison.OrdinalIgnoreCase);
                if (envRequests && allowPlaintextFallback)
                {
                    return new PlaintextCredentialStore(@namespace);
                }
                return new SecretServiceCollection(@namespace);
            }

            throw new PlatformNotSupportedException(
                $"Credential storage is not supported on the current OS.");
        }
    }
}
