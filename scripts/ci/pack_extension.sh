#!/usr/bin/env bash
# Build and check the extension of one release tag for one platform. The release and its rehearsal in Full verification
# both run this. Usage: pack_extension.sh <tag> <target>, after "npm ci" in src/PPDS.Extension. The tag must exist on the
# checked-out commit. Writes src/PPDS.Extension/ppds-<target>.vsix. Nothing is published.
set -euo pipefail

tag=$1
target=$2
version=$(python scripts/ci/verify_release_inputs.py extension-version --tag "$tag")
commit=$(git rev-parse HEAD)
rid=$(python -c '
import sys
sys.path.insert(0, ".")
from scripts.ci.verify_public_release import MARKETPLACE_TARGETS
print(MARKETPLACE_TARGETS[sys.argv[1]], end="")
' "$target")

(
  cd src/PPDS.Extension
  # The whole folder is packaged, so the CLI of another platform must not be left in it.
  rm -rf bin
  npm run bundle:cli -- --rid "$rid" --expected-version "$version"
  # package.json in the repository has no real version. This writes the one of the tag into the package only.
  npx --no-install vsce package "$version" --no-update-package-json --target "$target" --out "ppds-$target.vsix" \
    --baseImagesUrl "https://raw.githubusercontent.com/joshsmithxrm/power-platform-developer-suite/$commit/src/PPDS.Extension/"
)
python scripts/ci/verify_release_inputs.py vsix --tag "$tag" --target "$target" --source "$commit" \
  --extension-root src/PPDS.Extension --path "src/PPDS.Extension/ppds-$target.vsix"
