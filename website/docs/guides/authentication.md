---
sidebar_position: 1
title: Authentication
description: Configure authentication for Power Platform environments
---

# Authentication

Power Platform Developer Suite (PPDS) uses profile-based authentication. You
create a profile once — interactively, with a service principal, with a
certificate, or via federated/managed identity — and every subsequent CLI
call reuses that profile. [Programs in C#](#sign-in-from-c) sign in on their own. Profiles are stored per-machine and secrets
are kept in the OS secure credential store.

## Quick start (interactive)

For local development, run `ppds auth create` with no flags. PPDS opens the
system browser for Microsoft Entra sign-in, or falls back to device code if a
browser is unavailable.

```bash
ppds auth create
```

After sign-in, PPDS saves the profile, marks it active, and prints the
identity, cloud, and (if resolved) environment. From that point on, every
`ppds` command uses this profile until you select a different one.

Commands started together share the saved sign-in. If PPDS cannot read it, check the cache permissions and unlock your system credential store. You can also run `ppds auth create` again in your terminal. When sign-in is required, a connection prompts once and allows up to five minutes to finish.

For scripts and agents, set `PPDS_NO_INTERACTIVE_SIGN_IN=1` after signing in. Child processes inherit the setting. Clear it in your own terminal before signing in again.

## Profile management

The `ppds auth` command group manages profiles. Every subcommand operates on
profiles stored locally — none of them initiate a network login except
`create`.

| Subcommand | Purpose |
|------------|---------|
| `create`   | Create and store a new authentication profile. |
| `list`     | List all profiles and show which one is active. |
| `select`   | Make an existing profile active (by `--index` or `--name`). |
| `delete`   | Delete a profile and its stored credentials. |
| `update`   | Change a profile's name or default environment. |
| `name`     | Rename an existing profile. |
| `clear`    | Delete all profiles, token caches, and stored credentials. |
| `who`      | Show the current active profile, identity, and token status. |

Profile names are optional, limited to 30 characters, and must start and end
with a letter or number.

## Auth methods

`ppds auth create` infers the auth method from the flags you pass. Every
method supports `--cloud` (values: `Public`, `UsGov`, `UsGovHigh`, `UsGovDod`,
`China`; default `Public`) and an optional `--name`.

### Interactive browser

Best for local development on a machine with a GUI. Default when no other auth
flags are supplied.

```bash
ppds auth create --environment https://yourorg.crm.dynamics.com
```

`--environment` (short: `-e`) accepts a URL, environment ID, unique name, or
a partial display name — PPDS resolves partial names via Global Discovery.

The browser window can open behind other windows or on another screen. PPDS waits
up to 5 minutes for the sign-in. To stop earlier, press Ctrl+C, or **Cancel** in
the VS Code notification.

### Device code

Use on headless machines, remote shells, or containers where no browser is
available.

```bash
ppds auth create --deviceCode --tenant <tenant-id>
```

PPDS prints a verification URL and code. Open the URL on any device, enter the
code, and complete sign-in there.

### Service principal (client secret)

Best for long-running automation where a secret can be rotated.

```bash
ppds auth create \
  --applicationId <app-id> \
  --clientSecret <secret> \
  --tenant <tenant-id> \
  --environment https://yourorg.crm.dynamics.com
```

Service principals cannot use Global Discovery, so `--environment` must be a
full Dataverse URL.

### Service principal (certificate file)

Stronger than a client secret: the private key is never sent anywhere.

```bash
ppds auth create \
  --applicationId <app-id> \
  --certificateDiskPath /path/to/cert.pfx \
  --certificatePassword <pfx-password> \
  --tenant <tenant-id> \
  --environment https://yourorg.crm.dynamics.com
```

`--certificatePassword` is optional if the PFX is not password-protected.

PPDS reads the certificate into memory each time it signs in, and copies it to no key store or certificate store.

#### Remove what earlier versions left

Before CLI 2.0.0, MCP server 1.3.0 and PPDS.Auth 1.2.1, each use of a certificate file could leave a copy of its private
key on the computer, without the file's password. Connecting also added the certificate to your personal certificate
store. If you used a certificate file with an earlier version, update PPDS, close it, and remove the copies.

**Windows.** First remove the certificate from your personal store. Skip this step if you installed it there yourself,
for example for a [certificate store](#service-principal-certificate-store) profile.

```powershell
Remove-Item Cert:\CurrentUser\My\<thumbprint> -DeleteKey
```

Then list the key files that belong to your certificate and that no installed certificate uses. This asks for the
file's password and deletes nothing:

```powershell
$pfx = Get-PfxCertificate -FilePath "C:\path\to\cert.pfx"
$rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]
$modulus = [Convert]::ToBase64String($rsa::GetRSAPublicKey($pfx).ExportParameters($false).Modulus)

# Keys that an installed certificate uses are not leftovers.
$inUse = Get-ChildItem Cert:\ -Recurse | Where-Object HasPrivateKey | ForEach-Object {
    try { Split-Path $rsa::GetRSAPrivateKey($_).Key.UniqueName -Leaf } catch { }
}

$leftovers = Get-ChildItem "$env:ProgramData\Microsoft\Crypto\RSA\MachineKeys" -File -Force | Where-Object Name -NotIn $inUse | Where-Object {
    try {
        $csp = New-Object Security.Cryptography.CspParameters 24, "Microsoft Enhanced RSA and AES Cryptographic Provider", $_.Name
        $csp.Flags = "UseMachineKeyStore", "UseExistingKey", "NoPrompt"
        $key = New-Object Security.Cryptography.RSACryptoServiceProvider $csp
        [Convert]::ToBase64String($key.ExportParameters($false).Modulus) -eq $modulus
    } catch { $false }
}
$leftovers
```

Check the list, then delete those files:

```powershell
$leftovers | Remove-Item -Force
```

Never empty the `MachineKeys` folder or delete files from it by date or size. Windows and other programs, such as web
servers, keep their own keys there. A file the commands do not list is not a copy of this certificate's key, or your
account cannot read it.

**Linux.** Delete `~/.dotnet/corefx/cryptography/x509stores/my/<thumbprint>.pfx`, unless another .NET program of yours
uses it.

**macOS.** In Keychain Access, delete the certificate and its private key from the login keychain, unless you added
them yourself.

If other people could read the computer's disk or its backups, replace the certificate in Microsoft Entra ID as well.

### Service principal (certificate store)

Windows only. Uses a certificate already installed in the current user's
personal store.

```bash
ppds auth create \
  --applicationId <app-id> \
  --certificateThumbprint <40-char-thumbprint> \
  --tenant <tenant-id> \
  --environment https://yourorg.crm.dynamics.com
```

### Managed identity

For code running on an Azure resource (VM, App Service, Functions, AKS) with a
system-assigned or user-assigned managed identity.

```bash
# System-assigned
ppds auth create --managedIdentity --environment https://yourorg.crm.dynamics.com

# User-assigned (pass the managed identity's client ID)
ppds auth create \
  --managedIdentity \
  --applicationId <user-assigned-client-id> \
  --environment https://yourorg.crm.dynamics.com
```

### GitHub Federation

For GitHub Actions workflows using workload identity federation — no secrets
in the repo.

```bash
ppds auth create \
  --githubFederated \
  --applicationId <app-id> \
  --tenant <tenant-id> \
  --environment https://yourorg.crm.dynamics.com
```

Configure a federated credential on the app registration targeting your GitHub
repo and workflow. The Actions runner must request an OIDC token
(`id-token: write` permission).

### Azure DevOps Federation

For Azure Pipelines tasks using workload identity federation.

```bash
ppds auth create \
  --azureDevOpsFederated \
  --applicationId <app-id> \
  --tenant <tenant-id> \
  --environment https://yourorg.crm.dynamics.com
```

Configure a federated credential on the app registration targeting your ADO
service connection.

## Azure AD setup (for service principal)

Before creating a service principal profile, complete these four steps in the
Azure portal and Power Platform admin center:

1. **Register an application** in Microsoft Entra ID. Record the Application
   (client) ID and Directory (tenant) ID.
2. **Create a client secret** (or upload a certificate) under *Certificates &
   secrets*.
3. **Grant Power Platform admin access** — in the Power Platform admin
   center, add the app registration as an *Application user* on the target
   environment.
4. **Assign a security role** (e.g., *System Customizer* for read, *System
   Administrator* for full access) to that application user.

## Environment variable auth (CI/CD)

Starting with CLI 2.0.0, set all four required variables and omit `--profile`
to connect with the supplied credentials and URL. This works without a profile
file and takes precedence over a saved active profile.

| Variable                | Required | Description                        |
|-------------------------|----------|------------------------------------|
| `PPDS_CLIENT_ID`        | Yes      | Application (client) ID.           |
| `PPDS_CLIENT_SECRET`    | Yes      | Client secret.                     |
| `PPDS_TENANT_ID`        | Yes      | Directory (tenant) ID.             |
| `PPDS_ENVIRONMENT_URL`  | Yes      | Full Dataverse URL (`https://…`).  |
| `PPDS_CLOUD`            | No       | `Public` (default), `UsGov`, `UsGovHigh`, `UsGovDod`, `China`. |

Setting only one to three required variables is an error. With all four set,
an explicit `--profile` must use client-secret auth with the same application,
tenant and cloud. Its saved target must match `PPDS_ENVIRONMENT_URL` unless
you override it with `--environment`. If supplied, `--environment` must be
the matching full URL. The CLI refuses conflicts before connecting.

```yaml
# GitHub Actions
- name: Deploy solution
  env:
    PPDS_CLIENT_ID: ${{ secrets.PPDS_CLIENT_ID }}
    PPDS_CLIENT_SECRET: ${{ secrets.PPDS_CLIENT_SECRET }}
    PPDS_TENANT_ID: ${{ secrets.PPDS_TENANT_ID }}
    PPDS_ENVIRONMENT_URL: ${{ secrets.PPDS_ENVIRONMENT_URL }}
  run: ppds solutions import ./out/MySolution.zip --confirm-env "$PPDS_ENVIRONMENT_URL"
```

Starting with CLI 2.0.0, `--confirm-env` confirms which environment a command
may write to. Every command that changes Dataverse takes it. It is needed for
Production. A sandbox, developer or trial environment does not need it, unless
you saved its type as Production, but it does no harm there. Leave it out with
an earlier version, where most commands do not know the option.

## Sign in from C# {#sign-in-from-c}

[`PPDS.Dataverse`](../reference/libraries/index.md#ppdsdataverse) signs in by itself. Set the
sign-in on each `DataverseConnection` of the connection pool. It does not use the
profiles of the CLI.

```csharp
using Microsoft.Extensions.DependencyInjection;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Pooling;

var services = new ServiceCollection();
services.AddLogging();
services.AddDataverseConnectionPool(options =>
{
    options.Connections.Add(new DataverseConnection("Primary")
    {
        Url = "https://yourorg.crm.dynamics.com",
        TenantId = "<tenant-id>",
        ClientId = "<app-id>",
        ClientSecret = Environment.GetEnvironmentVariable("DATAVERSE_SECRET")
    });
});
```

A client secret is the default. For another way to sign in, set `AuthType`:

| `AuthType` | Also set |
|---|---|
| `ClientSecret` | `ClientId` and `ClientSecret`, or `ClientSecretKeyVaultUri` for a secret in Azure Key Vault |
| `Certificate` | `ClientId` and `CertificateThumbprint` of a certificate in the Windows certificate store |
| `OAuth` | `ClientId` and `RedirectUri`; the user signs in |

For a managed identity, a federated identity, a certificate file or a device
code, get the token yourself. Create the `ServiceClient` with it and build the
pool from a `ServiceClientSource`, in place of `AddDataverseConnectionPool`. This
example uses a managed identity and the `Azure.Identity` package:

```csharp
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;

var url = "https://yourorg.crm.dynamics.com";
var credential = new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);
var client = new ServiceClient(new Uri(url), async _ =>
{
    var request = new TokenRequestContext([$"{url}/.default"]);
    return (await credential.GetTokenAsync(request)).Token;
});

var services = new ServiceCollection();
services.AddLogging();
services.RegisterDataverseServices();
services.AddSingleton<IDataverseConnectionPool>(provider => new DataverseConnectionPool(
    [new ServiceClientSource(client, "Primary")],
    provider.GetRequiredService<IThrottleTracker>(),
    new ConnectionPoolOptions(),
    provider.GetRequiredService<ILogger<DataverseConnectionPool>>()));
```

The `PPDS.Auth` package, which had a provider for each of these, is
[not published any more](../reference/libraries/index.md#ppdsauth).

## Verify connection

Run `ppds auth who` to show the active profile, identity, token status, and
environment. Add `--profile <name>` to show another profile.

```bash
ppds auth who
```

Example output:

```
Connected as user@contoso.com

Method:                      InteractiveBrowser
Type:                        Msal
Cloud:                       Public
Tenant Id:                   00000000-0000-0000-0000-000000000000
User:                        user@contoso.com
Entra ID Object Id:          11111111-1111-1111-1111-111111111111
Token Expires:               2026-04-17 14:30:00 +00:00
Authority:                   https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000
Environment Id:              22222222-2222-2222-2222-222222222222
Organization Friendly Name:  Contoso Dev
```

Use `ppds auth who --output-format json` for machine-readable output.

## Troubleshooting

### "AADSTS50011: Reply URL mismatch"

The app registration is missing the required redirect URI. Under
*Authentication* > *Platform configurations*, add `http://localhost` to the
**Mobile and desktop applications** platform.

### "Service principals require a full environment URL"

Service principals cannot access Global Discovery, so they cannot resolve
partial names like `Dev` or `Production`. Pass the full Dataverse URL to
`--environment` (for example, `https://yourorg.crm.dynamics.com`).

### "Insufficient privileges"

The authenticated identity lacks a security role on the target environment.
Add the user or application user in the Power Platform admin center and
assign at least *System Customizer* (read) or *System Administrator* (full).

### Stale tokens or corrupted state

Clear all profiles, cached tokens, and stored credentials, then re-create a
profile:

```bash
ppds auth clear
ppds auth create
```

## Next steps

- [CLI Command Reference](/docs/reference/cli)
- [Libraries Overview](/docs/reference/libraries)
