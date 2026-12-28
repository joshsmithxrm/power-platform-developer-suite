---
title: "Notice: web resource pull could overwrite a file outside the folder"
description: From CLI 1.1.0 to 2.1.0, ppds webresources pull could overwrite a file elsewhere, and so run code, if someone else prepared the folder
sidebar_position: 9
---

# Notice: web resource pull could overwrite a file outside the folder

> **Fixed in 2.1.1.** Go to your home folder and run `dotnet tool update --global PPDS.Cli`. Until then, pull only into a new folder or one that you pulled yourself.

**Affected:** PPDS CLI 1.1.0 through 2.1.0. There is no fixed 1.x version. PPDS for VS Code, the MCP server and the libraries don't offer this command.

## What is wrong

`ppds webresources pull` followed symbolic links in the folder it writes to, also to places outside it. So a folder that someone else prepared, such as a cloned repository, could make it overwrite or create a file elsewhere on your computer. The file then holds PPDS's tracking data or the text of a web resource. The person who prepared the folder can put text of their own into the tracking data. In a file that your computer runs, such as a shell profile, that text can run code with your permissions.

Opening or cloning such a folder does nothing by itself. We know of no case in which this was used.

## Am I affected?

Only if you ran `ppds webresources pull` into a folder with files from someone you don't trust. On Windows, Git normally doesn't create symbolic links, so a cloned repository is unlikely to contain one.

## What to check

1. Look for links in the folder: `find . -type l -ls` on Linux and macOS, `Get-ChildItem -Recurse -Force -Attributes ReparsePoint` in PowerShell.
2. PPDS moves or removes a link named `.ppds/webresources.json.tmp`: after a pull it is `.ppds/webresources.json`, or it is gone. In a repository, look for it in the original, for example with `git ls-files -s .ppds` in the pulled folder. A line that starts with `120000` is a link.
3. If a link leads out of the folder, look at the file it names. If it holds web resource text or JSON with `environmentUrl` and `resources` in it, restore it from a backup.
4. If that file can start programs, such as a shell profile, treat the computer as you would after running an unknown program.

## The fix

From 2.1.1, `pull` reports an error for each web resource whose place in the folder is a link that leads out of it, and pulls the rest. It also doesn't follow links into dot folders such as `.git`. `push` refuses such links as well, and no longer sends a dot file such as `.env` that belongs to no web resource of that name.

**If you link files into the folder yourself, this affects you too:** replace a link that leads outside, or into a folder such as `.build`, with a real file or folder. Other links inside the folder still work.

PPDS does not check whether every other file is meant to be a web resource. So still look through a folder from someone else before you push it.

The [security advisory](https://github.com/joshsmithxrm/power-platform-developer-suite/security/advisories) has the severity.
