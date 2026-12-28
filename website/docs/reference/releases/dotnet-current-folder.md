---
title: "Notice: updating PPDS or collecting logs could run code from the current folder"
description: Up to CLI 2.0.2, ppds version --update and ppds logs dump could run code from a folder that someone else prepared
sidebar_position: 8
---

# Notice: updating PPDS or collecting logs could run code from the current folder

> **Fixed in 2.1.0.** Go to your home folder and run `dotnet tool update --global PPDS.Cli`. Until then, don't run `ppds version --update` or `ppds logs dump` in a folder that comes from someone else.

**Affected:** PPDS CLI 1.0.0 through 2.0.2, and `ppds version --update` in 1.0.0-beta.14 as well. The native CLI programs from the GitHub releases are affected by `ppds logs dump` only. There is no fixed 1.x version. PPDS for VS Code, the MCP server and the libraries don't use these commands.

## What is wrong

`ppds version --update` and `ppds logs dump` start `dotnet`. They started it in the folder you were in, and `dotnet` follows two files that it finds there or in a folder above:

- `global.json` can name a .NET SDK in that same folder, which then runs. This needs .NET 10 on your computer.
- `nuget.config` can name another package source. The update could then install a package that only looks like PPDS.Cli.

So if you ran one of these two commands in a folder that someone else prepared, such as a cloned repository, code from that folder could run with your permissions. Opening the folder, or running any other `ppds` command in it, does not do this.

We know of no case in which this was used.

## Am I affected?

Only if you ran `ppds version --update` or `ppds logs dump` inside a folder with files from someone you don't trust.

On Linux and macOS, `ppds version --update` in 1.x did not update anything because of another fault, so there only `ppds logs dump` matters for 1.x.

## What to check

1. In that folder and the folders above it, look for a `global.json` with `paths` in it, and for a `nuget.config` that you did not write.
2. If you find one that you can't explain, treat the computer as you would after running an unknown program. Replace the secrets that were stored on it.
3. In any case you can install PPDS again from nuget.org. In your home folder, run `dotnet tool uninstall --global PPDS.Cli` and then `dotnet tool install --global PPDS.Cli`.

## What to do until you update

Run both commands in your home folder.

## The fix

From 2.1.0, PPDS starts `dotnet` in your home folder. A `nuget.config` or `global.json` there, and your own NuGet settings, still count. If you kept the package source for PPDS in a `nuget.config` in a project folder, add it to your own NuGet settings.

`dotnet` itself always follows these files. So don't run `dotnet` commands of your own in a folder that you don't trust either.

The [security advisory](https://github.com/joshsmithxrm/power-platform-developer-suite/security/advisories) has the severity.
