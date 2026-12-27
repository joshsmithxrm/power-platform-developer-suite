# Security Policy

## Supported Versions

From PPDS 2.0, the CLI, the MCP server, PPDS.Dataverse and PPDS.Migration share one version ([docs/VERSIONING.md](docs/VERSIONING.md), section 1). Security and data-correctness fixes are released for the current major version of each package only:

| Package | Supported |
|---------|-----------|
| PPDS.Cli (.NET tool and native binaries) | 2.x |
| PPDS.Mcp | 2.x |
| PPDS.Dataverse | 2.x |
| PPDS.Migration | 2.x |
| PPDS for VS Code | 2.x |
| PPDS.Plugins | 3.x |

A version not listed is not supported. That includes every 1.x version of the CLI, the MCP server, the libraries and the extension, and PPDS.Plugins 1.x and 2.x.

PPDS.Query and PPDS.Auth are no longer published, and their 1.x versions are not supported. PPDS.Query is retired. The code of PPDS.Auth is part of the CLI and the MCP server.

### When a new major version ships

The earlier major gets no further releases: no security fixes, no data-correctness fixes and no backports ([docs/VERSIONING.md](docs/VERSIONING.md), section 7; for 1.x, [decided on 2026-11-19](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1746#issuecomment-7020941110)). If you use PPDS 1.x, read the notices about [SQL](website/docs/reference/releases/data-correctness-1x.md), [plug-in trace deletion](website/docs/reference/releases/trace-deletion-1x.md) and [saved profiles](website/docs/reference/releases/saved-profiles-1x.md), and the [upgrade guide](website/docs/guides/upgrade-to-2.0.md). If you ran `ppds data import` with any version before 2.0.2, read the notice about [user columns](website/docs/reference/releases/user-columns-import.md). Two more notices are about versions before 2.0.2: [environment addresses with `http://`](website/docs/reference/releases/http-addresses.md) and [web resource push](website/docs/reference/releases/webresources-push-outside-folder.md). If you ran `ppds version --update` or `ppds logs dump` with a version before 2.1.0 in a folder from someone else, read the notice about [the current folder](website/docs/reference/releases/dotnet-current-folder.md). If you ran `ppds webresources pull` with a version before 2.1.1 in a folder from someone else, read the notice about [web resource pull](website/docs/reference/releases/webresources-pull-outside-folder.md). If you used any version before 2.1.0, read the notice about [wrong targets and wrong data](website/docs/reference/releases/data-correctness-2.0.md).

**Recommendation:** Always use the latest version for best security and features.

---

## Reporting a Vulnerability

We take security vulnerabilities seriously. If you discover a security issue, please follow these steps:

### 1. Do NOT Open a Public Issue

Security vulnerabilities should **not** be reported via public GitHub issues. Public disclosure could put users at risk before a fix is available.

### 2. Report Privately

**Use GitHub's private vulnerability reporting:**
1. Go to the [Security tab](https://github.com/joshsmithxrm/power-platform-developer-suite/security)
2. Click "Report a vulnerability"
3. Fill out the form with details

### 3. Include in Your Report

- **Description**: Clear description of the vulnerability
- **Impact**: What an attacker could do (credential exposure, data access, etc.)
- **Steps to Reproduce**: Detailed steps or proof-of-concept code
- **Affected Packages**: Which PPDS packages are vulnerable
- **Suggested Fix**: If you have ideas (optional)

### 4. Response Timeline

- **Acknowledgment**: Within 48 hours
- **Initial Assessment**: Within 5 business days
- **Fix Development**: Depends on severity (critical: 7-14 days, high: 14-30 days)
- **Security Release**: Coordinated disclosure after fix is ready

---

## Security Practices

### What We Do

1. **Dependency Scanning**: Automated checks for vulnerable dependencies (GitHub Dependabot)
2. **Code Reviews**: All PRs reviewed for security issues
3. **Strong Naming**: All plugin assemblies are strong-named (required for Dataverse sandbox)
4. **Credential Protection**: Connection strings redacted from logs and error messages
5. **Static Analysis**: CodeQL and bot-based security review on PRs

### Credential Handling (PPDS.Auth)

**Authentication profiles** are stored securely:
- **Profile metadata** (environment URLs, tenant IDs): in `profiles.json` in your user folder, without secrets
- **Client secrets and passwords**: in the credential store of the operating system (Windows Credential Manager, macOS Keychain or libsecret on Linux). On Linux they are saved as plain text only if you ask for it when you create the profile
- **Tokens**: in the MSAL token cache, which Windows and macOS protect. On Linux it uses the keyring (libsecret), or a file that is not encrypted when there is no keyring

With the four `PPDS_*` sign-in variables, the CLI needs no profile and saves no secret.

**Best practices for users:**
- Use OIDC federation (GitHub Actions, Azure DevOps) instead of client secrets when possible
- Never commit credentials to source control
- Use environment variables for secrets in CI/CD
- Rotate client secrets regularly (90-day maximum recommended)

### Connection String Security (PPDS.Dataverse, PPDS.Migration)

- Connection strings are **never logged**, even at verbose level
- Error messages redact sensitive portions of connection info
- No PII is written to logs during migration operations

### CLI Input Validation (PPDS.Cli)

- Command options are validated before use
- Paths inside plug-in packages are checked before anything is extracted
- URLs are validated for proper format

---

## Known Security Considerations

### 1. Local Token Cache

MSAL caches tokens locally for convenience. The cache location varies by platform:
- **Windows**: `%LOCALAPPDATA%\PPDS\`
- **macOS**: the Keychain
- **Linux**: the keyring, or `~/.ppds/` when there is no keyring

**Mitigation:** Windows, macOS and the Linux keyring protect the cache. On Linux without a keyring it is a file that is not encrypted. On a shared machine, run `ppds auth clear` after use. It deletes all profiles, their saved secrets and the saved sign-in tokens: the token cache file and, on macOS and Linux, the entry in the Keychain or keyring. If something cannot be removed, the command says so.

### 2. CLI History

Commands with `--clientSecret` appear in shell history.

**Mitigation:** Set all four sign-in variables instead, and create no profile:
```bash
export PPDS_CLIENT_ID="$APP_ID"
export PPDS_CLIENT_SECRET="$SECRET"   # from your CI system's secret store
export PPDS_TENANT_ID="$TENANT_ID"
export PPDS_ENVIRONMENT_URL="https://yourorg.crm.dynamics.com"
ppds solutions list
```

### 3. NuGet Package Integrity

Packages are signed but not with a code signing certificate.

**Mitigation:** Verify package hashes against NuGet.org published values for sensitive deployments.

---

## Security Updates

### How to Stay Informed

1. **Watch this repository** (Releases only or All Activity)
2. **Check [CHANGELOG.md](CHANGELOG.md)**, which also links the changelogs of the extension and PPDS.Plugins, for security fixes (marked with "Security")
3. **Subscribe to GitHub Security Advisories** for this repo

### Applying Security Updates

```bash
# Update CLI tool
dotnet tool update -g PPDS.Cli

# Update NuGet packages
dotnet add package PPDS.Dataverse  # Gets latest version
dotnet add package PPDS.Migration
```

---

## Security Checklist for Contributors

If you're contributing code, please review:

- [ ] No hardcoded credentials or secrets
- [ ] User input validated and sanitized
- [ ] Connection strings not logged (use redaction helpers)
- [ ] Error messages don't leak sensitive information
- [ ] No logging of tokens, secrets, or credentials
- [ ] Dependencies up-to-date (`dotnet list package --outdated`)
- [ ] XML documentation doesn't expose internal security details

---

## Disclosure Policy

### Coordinated Disclosure

We follow **coordinated disclosure**:
1. Reporter notifies us privately
2. We develop and test a fix
3. We release patched packages
4. We publish a security advisory
5. Reporter can publish details (after patch release)

**Typical timeline:** 30-90 days from report to public disclosure

---

## Contact

- **Security Issues**: [GitHub Private Vulnerability Reporting](https://github.com/joshsmithxrm/power-platform-developer-suite/security/advisories/new)
- **General Security Questions**: Open a [GitHub Discussion](https://github.com/joshsmithxrm/power-platform-developer-suite/discussions)
- **Non-Security Bugs**: Open a [GitHub Issue](https://github.com/joshsmithxrm/power-platform-developer-suite/issues)

---

**Thank you for helping keep PPDS secure!**
