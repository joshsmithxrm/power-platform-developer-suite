# Sign-in and profiles

Why `PPDS.Auth` stores and uses sign-ins the way it does. The code is in
[`src/PPDS.Auth`](../../src/PPDS.Auth).

## Where things are stored

**Profiles and secrets are kept apart.** `profiles.json` says who you are and which environment you
chose. Client secrets, certificate passwords and user passwords go to the credential store of the
operating system: Windows Credential Manager, macOS Keychain or libsecret on Linux. A copied or
leaked profile file holds no secret.

**Secrets are filed under the application ID**, or the user name for password sign-in. Two profiles for
the same application share one secret, and renaming a profile does not lose it.

**Plain text is only for Linux, and only on request.** Build servers often have no libsecret. The user
must ask for the plain-text fallback when creating the profile. It is never chosen automatically
because libsecret is missing. Later commands don't ask again: they look in the plain-text file first and
then in libsecret. A secret saved again without the option moves to libsecret.

**The credential store code is a copy, on purpose.** `Internal/CredentialStore` holds a small part of
Microsoft's git-credential-manager, under the MIT licence. The ready-made package around the same
code (`Devlooped.CredentialManager`) ships its binaries under a licence with a fee clause, which fails
legal review in many companies. Keep the licence headers in those files and the
entry in [`THIRD_PARTY_NOTICES.md`](../../THIRD_PARTY_NOTICES.md).

## Several programs share one profile file

The CLI, the daemon behind the VS Code extension and the MCP server all use `profiles.json`, and the
daemon stays open for hours. [`ProfileStore`](../../src/PPDS.Auth/Profiles/ProfileStore.cs) therefore
follows these rules:

- A load reads the file again, so a program sees what another one saved.
- A save takes a lock across programs, reads the file again and applies only what the caller changed.
  Writing the whole collection back would undo another program's change.
- The lock is held for one read and write, never during a sign-in or a network call.
- A save that would change a profile that another program deleted or replaced is refused.
- A file that cannot be read is never deleted. Only a file that is clearly in the old version 1 format
  is, and the user then signs in again.

## Signing in

**Remember the account, not only the user name.** The profile keeps MSAL's `HomeAccountId`. Without it,
MSAL cannot tell which cached account to use when a person has several, and asks them to sign in again.

**Look up environments with the `organizations` authority.** Global Discovery works across tenants.
Creating a profile and discovery use the same authority, so discovery can reuse the token that was
just cached. Only the connection to an environment uses the tenant's own authority. Device code
sign-in with `--tenant` is the exception: it uses that tenant's authority from the start.

**Service principals find environments another way.** Global Discovery accepts only signed-in people.
[`BapEnvironmentService`](../../src/PPDS.Auth/Discovery/BapEnvironmentService.cs) asks the Power
Platform admin API instead. It works only after an administrator has registered the application there
with `New-PowerAppManagementApp`. With a full environment URL, neither lookup is needed.

**Environment variables replace the whole profile.** `PPDS_CLIENT_ID`, `PPDS_CLIENT_SECRET`,
`PPDS_TENANT_ID` and `PPDS_ENVIRONMENT_URL` make a temporary profile for build servers. If only some
are set, that is an error. Falling back to a saved profile could run the job as someone else, or
against another environment. `PPDS_SPN_SECRET` is different: it only supplies the secret for a saved
profile.

**`ProfileConnectionSource` joins the two libraries.** It turns a profile into a connection source for
the pool, so `PPDS.Dataverse` needs to know nothing about profiles.

## Never hang, never surprise

A sign-in can wait for a person who isn't there. Several limits prevent that:

| Step | Limit |
|---|---|
| Reading the secret and building the provider | 20 seconds |
| Connecting to Dataverse | 60 seconds, not counting time in a sign-in prompt |
| A sign-in in the browser | 5 minutes, then `Auth.SignInTimedOut` |
| A device code while the pool connects | 5 minutes. For `ppds auth create` and the list of environments, until Microsoft's code expires |
| Sign-in prompts while the pool connects | One per connection attempt |
| Waiting for the token cache check of another process | 5 seconds |

**A broken token cache is an error, not a reason to prompt.** If the saved sign-in cannot be read, the
user gets `Auth.TokenCacheUnavailable` with the cause. Treating it as "not signed in" would open a
browser on every call and hide the real problem.

**A profile never signs in as someone else.** The saved sign-in is found by the profile's object ID. The user
name counts only when the object ID can't be compared, because a name can later go to someone else. If the
sign-in isn't there, PPDS asks for a sign-in. If another account then signs in, PPDS refuses with
`Auth.WrongAccount` and doesn't record that account. The rule is in
[`MsalAccountHelper`](../../src/PPDS.Auth/Credentials/MsalAccountHelper.cs).

**The user knows that a browser opened, and can stop waiting.** The window can open on another screen.
[`BrowserSignIn`](../../src/PPDS.Auth/Credentials/BrowserSignIn.cs) says so before each one. The CLI writes
it to stderr, and Ctrl+C stops it. The daemon sends `auth/browserSignIn`, whichever request needed the
sign-in, and the extension shows a notification whose Cancel sends `auth/cancelBrowserSignIn`. A sign-in
that was cancelled or took too long is not tried again by the pool.

**Prompts can be blocked.** The AppContext switch `PPDS.BlockInteractiveSignIn`, or
`PPDS_NO_INTERACTIVE_SIGN_IN=1` for child processes, refuses browser and device-code sign-in with
`Auth.InteractiveSignInBlocked`. Silent sign-in and service principals still work. Tests turn it on, so
that a test can never open a real sign-in. The rule is in
[`InteractiveSignInGuard`](../../src/Shared/InteractiveSignInGuard.cs), which both libraries use.

## When you change this code

- Don't put a secret in `profiles.json`, a log line or an error message.
- Don't hold the profile lock while waiting for a person or the network.
- New ways to sign in must check `InteractiveSignInGuard` before they show anything, and pass the result
  through `MsalAccountHelper.RequireAccount`. One that opens a browser runs in `BrowserSignIn.RunAsync`.
- If the environment or identity is unclear, stop. Don't pick one.
