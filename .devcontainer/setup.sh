#!/bin/bash
# PPDS devcontainer post-create setup
set -e

# Trust only the mounted workspace and its existing worktrees.
git config --global --add safe.directory "$PWD"
for wt_dir in .worktrees/*/; do
    [ -d "$wt_dir" ] || continue
    git config --global --add safe.directory "$PWD/${wt_dir%/}"
done

echo "=== Restoring .NET packages ==="
dotnet restore PPDS.sln

# postCreateCommand may run as root depending on devcontainer CLI version.
# dotnet restore creates obj/ dirs — if root-owned, MSBuild can't set timestamps
# (utimensat requires file ownership, not just write permission).
if [ "$(id -u)" = "0" ]; then
    echo "=== Fixing workspace ownership (running as root) ==="
    chown -hR --from=root vscode:vscode ./
fi

echo "=== Setup complete ==="
