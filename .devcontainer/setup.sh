#!/bin/bash
# PPDS devcontainer post-create setup
set -e

# The launcher runs the same check with a read-only mount before reusing
# a volume. Keep the probe compatible with the Alpine image's /bin/sh.
workspace_state() {
    # Keep a trailing sentinel so command substitution cannot discard an
    # extra empty URL. Check local configuration and Git's effective URLs.
    if [ -d .git ] && [ ! -L .git ] && [ -f PPDS.sln ] && [ ! -L PPDS.sln ] &&
       git -c safe.directory="$PWD" rev-parse --verify 'HEAD^{commit}' >/dev/null 2>&1 &&
       git -c safe.directory="$PWD" ls-files --error-unmatch PPDS.sln >/dev/null 2>&1 &&
       canonical='https://github.com/joshsmithxrm/power-platform-developer-suite.git' &&
       configured=$(git -c safe.directory="$PWD" config --local --get-all remote.origin.url && printf .) &&
       effective=$(git -c safe.directory="$PWD" remote get-url --all origin && printf .) &&
       [ "$configured" = "$(printf '%s\n.' "$canonical")" ] && [ "$effective" = "$configured" ]; then
        echo ready
    elif [ -r . ] && [ -x . ]; then
        for path in .[!.]* ..?* *; do
            if [ -e "$path" ] || [ -L "$path" ]; then
                echo unknown
                return
            fi
        done
        echo empty
    else
        echo unknown
    fi
}

state=$(workspace_state)
if [ "${1:-}" = --inspect ]; then
    echo "$state"
    exit 0
fi
if [ "$state" != ready ]; then
    echo "Expected a PPDS checkout. Inspect and back up any existing files, then run ./scripts/devcontainer.ps1 up from the host." >&2
    exit 1
fi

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
