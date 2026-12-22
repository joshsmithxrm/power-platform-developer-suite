#!/usr/bin/env bash
# Build and check every package of one release tag. The release and its rehearsal in Full verification both run this.
# Usage: pack_release.sh <tag> <output folder>. The tag must exist on the checked-out commit. Nothing is published.
set -euo pipefail

tag=$1
output=$2
packages=$(python -c '
import sys
sys.path.insert(0, ".")
from scripts.ci.verify_public_release import packages_from_tag
print(*packages_from_tag(sys.argv[1])[0], end="")
' "$tag")

dotnet restore
dotnet build --configuration Release --no-restore
for package in $packages; do
  dotnet pack "src/$package/$package.csproj" --configuration Release --no-build --output "$output"
done
python scripts/ci/verify_release_inputs.py nuget --tag "$tag" --directory "$output"
