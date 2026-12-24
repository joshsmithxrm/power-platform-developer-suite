---
title: "Notice: web resource push could send a file from outside the folder"
description: From CLI 1.1.0 to 2.0.1, ppds webresources push could upload a text file from outside a folder that someone else prepared
sidebar_position: 6
---

# Notice: web resource push could send a file from outside the folder

> **Fixed in 2.0.2.** Update PPDS CLI to 2.0.2 or later. Until then, push only folders that you pulled yourself.

**Affected:** PPDS CLI 1.1.0 through 2.0.1. There is no fixed 1.x version. PPDS for VS Code, the MCP server and the libraries are not affected.

## What is wrong

`ppds webresources push` reads from the tracking file `.ppds/webresources.json` which files to upload. It did not check that they are inside the folder, and it followed symbolic links and Windows junctions to places outside it. So a text file from elsewhere on your computer could be uploaded as the content of a web resource. Users with access to web resources in that environment could then read it.

We know of no case in which this was used.

## Am I affected?

Only if you ran `ppds webresources push` on a folder that someone else had prepared, or on one with links to files outside it. A tracking file that `ppds webresources pull` wrote never names a file outside the folder.

## What to check

1. In `.ppds/webresources.json`, look at each `localPath`. It must be a path inside the folder, without `..` and not a full path.
2. Look for symbolic links and junctions in the folder that lead to other places.
3. If you find one, open the web resource it belongs to in each environment that you pushed to, and look at its content. If it holds something that is not meant for others, restore the right content and publish it. Replace any password or key that was in it.

## What to do until you update

For a folder from someone else, pull into a new folder and copy the files over, or do steps 1 and 2 before you push.

## The fix

From 2.0.2, `push` refuses such a folder before it sends anything, names the web resources and ends with exit code 3. **If you link your own build output into the folder, this affects you too:** copy the files there before you push, or have the build write into the folder. Links that stay inside the folder still work.

PPDS checks only that a file is inside the folder, not whether it is meant to be a web resource. So still look through a folder from someone else before you push it.

The [security advisory](https://github.com/joshsmithxrm/power-platform-developer-suite/security/advisories) has the severity.
