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
        /// Creates the secure <see cref="ICredentialStore"/> of the current OS. On Linux that is always
        /// libsecret. <c>NativeCredentialStore</c> opens the plaintext store itself.
        /// </summary>
        /// <param name="namespace">Credential namespace (used as prefix for service names).</param>
        public static ICredentialStore Create(string @namespace)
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
                return new SecretServiceCollection(@namespace);
            }

            throw new PlatformNotSupportedException(
                $"Credential storage is not supported on the current OS.");
        }
    }
}
