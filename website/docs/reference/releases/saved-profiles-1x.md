---
title: "Notice: saved profiles in PPDS 1.x"
description: PPDS 1.x deletes a profiles.json that it cannot read, and one PPDS program can undo the environment you selected in another
sidebar_position: 3
---

# Notice: saved profiles in PPDS 1.x

> **Fixed in 2.0.0.** Update PPDS CLI, PPDS for VS Code and PPDS.Mcp to 2.0.0 or later. Read the [upgrade guide](../../guides/upgrade-to-2.0.md) before you update. If you stay on 1.x, follow the steps below.

**Affected:** PPDS CLI 1.4.3 and earlier, the VS Code extension 1.6.3 and earlier, the MCP server 1.2.2 and earlier, and PPDS.Auth 1.1.2 and earlier. There is no fixed 1.x version.

## What is wrong

- **A profiles file that PPDS cannot read is deleted.** PPDS keeps your profiles in `profiles.json`. If the file is not valid JSON, the next PPDS command deletes it, with every profile in it. One extra comma after an edit by hand is enough. `ppds auth list` then says "No profiles configured." and does not say that it deleted a file.
- **This can also happen without an edit.** PPDS 1.x writes the file in place. On Linux, a command that reads it while another PPDS program is still writing can find half a file and delete it. On Windows such a command stops with an error and the file stays. But if a write is cut off, for example by a crash, the next command deletes the half file that is left.
- **One PPDS program can undo your selection in another.** The CLI, the terminal UI, the VS Code extension and the MCP server share the file, and each can save an older copy of the profiles over a newer one. The MCP server does this when an assistant uses `ppds_env_select`. This can undo `ppds auth select` or `ppds env select`, so a later command without `--profile` and `--environment` can run as the profile, or against the environment, that you had before.

## What can be lost

Every saved profile: its name, how it signs in, and its environment. PPDS cannot bring the file back, so you create the profiles and sign in again. Deleting the file changes nothing in Dataverse and discloses nothing.

A command that ran against the wrong environment can have changed data there.

## What to do

1. Update every PPDS program that you use to 2.0.0 or later: the CLI, the VS Code extension and the MCP server. They share one file, so a 1.x program that stays can still delete it or save an old copy over it.
2. Until then, keep a copy of `profiles.json`. It is in `%LOCALAPPDATA%\PPDS` on Windows and in `~/.ppds` on macOS and Linux, or in the folder that `PPDS_CONFIG_DIR` names. If your profiles are gone, put the copy back.
3. Do not edit the file by hand. Use [`ppds auth update`](../cli/auth/update.md) and [`ppds auth name`](../cli/auth/name.md).
4. Add `--profile`, and `--environment` with the full URL, to each command that connects, and above all to each command that writes.
5. If you use more than one PPDS program, and a write went to an environment that you did not expect, check the audit history of that environment.

## The fix

PPDS 2.0.0 does not delete or change a `profiles.json` that it cannot read. The command stops with exit code 3, names the file and says how to go on ([#2001](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2001)). It replaces the file as a whole when it saves, so another program never reads half of it. A save changes only what that program changed, so it keeps a selection made in another one ([#1828](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1828)).
