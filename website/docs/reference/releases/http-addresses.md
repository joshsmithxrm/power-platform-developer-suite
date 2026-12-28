---
title: "Notice: environment addresses that start with http://"
description: Before 2.0.2, PPDS connected to such an address without encryption, which could expose an access token or a client secret
sidebar_position: 5
---

# Notice: environment addresses that start with http://

> **Fixed in 2.0.2.** If you ever used an `http://` environment address with a client secret, create a new secret and delete the old one. Updating alone does not protect a secret that was already exposed.

**Affected:** every version before 2.0.2 of PPDS CLI, PPDS MCP, PPDS.Dataverse and PPDS for VS Code, and every version of PPDS.Auth, which gets no fix because it is no longer published. PPDS.Migration 2.0.0 and 2.0.1 bring the affected PPDS.Dataverse along, so update both.

## What is wrong

PPDS accepted an environment address that starts with `http://` and used it as given. This concerns profiles that sign in with a client secret or a certificate, and connections of that kind in an application that uses PPDS.Dataverse.

- Someone who can read the network traffic could obtain the access token for the environment, if the address answered over http.
- Someone who can change the network traffic could obtain the client secret, or an access token for another service that the application may use. With a certificate, they could obtain such an access token, but not the private key.

We know of no case in which this was used.

## Am I affected?

Only if you entered, saved or configured an address with `http://`. The addresses that PPDS finds itself start with `https://`. `ppds auth list` and the file `profiles.json` show the saved ones. Look also at the settings of your own applications and at your pipelines.

## What to do

1. Update to 2.0.2 or later.
2. If you used such an address with a **client secret**, create a new secret for the application in Microsoft Entra ID, switch to it and delete the old one. A certificate does not have to be replaced for this reason.
3. In both cases, look at the application's sign-ins, and at the changes it made in the environment and in the other services it may use.

Until you update, write environment addresses with `https://`.

## The fix

From 2.0.2, PPDS uses https for such an address, typed, saved or configured, and says so. Addresses on your own computer, such as `http://localhost`, stay as they are.

The [security advisory](https://github.com/joshsmithxrm/power-platform-developer-suite/security/advisories) has the severity and the affected versions of each package.
