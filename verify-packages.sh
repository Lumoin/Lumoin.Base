#!/bin/bash
# Verifies the NuGet signature of every package in the full dependency graph,
# runnable locally before pushing. When the repository has a NuGet.config, its
# trusted-signer requirements are applied too.
#
# The graph is enumerated from the packages*.lock.json files (direct and
# transitive packages) plus .config/dotnet-tools.json. Packages must be in the
# local cache (run a restore first); missing ones are reported, not failed,
# since for example RID-specific packages only appear after a matching publish.
#
# Requires jq (preinstalled on the GitHub-hosted runners and common locally).

set -u

cd "$(dirname "$0")" || exit 1

if ! command -v jq >/dev/null 2>&1; then
    echo "ERROR: jq is required to parse packages.lock.json files." >&2
    exit 2
fi

globalPackages="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
echo "NuGet global packages folder: '$globalPackages'."

configArguments=()
if [ -f NuGet.config ]; then
    configArguments=(--configfile NuGet.config)
fi

# Only the lock files that git tracks are part of the dependency graph; stray
# copies elsewhere in the working directory must not influence the result.
if ! lockFiles=$(git ls-files -- 'packages*.lock.json' '**/packages*.lock.json'); then
    echo "git ls-files failed. This script must live inside the repository." >&2
    exit 1
fi

# Unique "id|version" pairs from every tracked lock file, plus the local dotnet
# tools manifest.
pairs=$( {
    while IFS= read -r lockFile; do
        [ -n "$lockFile" ] || continue
        jq -r '.dependencies[] | to_entries[] | select(.value.type != "Project") | select(.value.resolved != null) | "\(.key)|\(.value.resolved)"' "$lockFile"
    done <<< "$lockFiles"
    if [ -f .config/dotnet-tools.json ]; then
        jq -r '.tools | to_entries[] | "\(.key)|\(.value.version)"' .config/dotnet-tools.json
    fi
} | tr -d '\r' | sort -fu )

total=$(printf '%s\n' "$pairs" | wc -l)
echo "Verifying '$total' packages (direct + transitive + tools)."

failed=0
missing=0
while IFS='|' read -r id version; do
    idLower=$(printf '%s' "$id" | tr '[:upper:]' '[:lower:]')
    versionLower=$(printf '%s' "$version" | tr '[:upper:]' '[:lower:]')
    packagePath="$globalPackages/$idLower/$versionLower/$idLower.$versionLower.nupkg"

    if [ ! -f "$packagePath" ]; then
        missing=$((missing + 1))
        echo "MISSING (not in local cache, skipping): '$id' '$version'."
        continue
    fi

    if ! output=$(dotnet nuget verify --all "$packagePath" ${configArguments[@]+"${configArguments[@]}"} 2>&1); then
        failed=$((failed + 1))
        echo "FAILED: '$id' '$version'."
        printf '%s\n' "$output"
    else
        echo "ok: '$id' '$version'."
    fi
done <<< "$pairs"

echo ""
echo "Verified: '$((total - failed - missing))', missing from cache: '$missing', failed: '$failed'."
if [ "$failed" -gt 0 ]; then
    echo "One or more package verifications failed."
    exit 1
fi

echo "All cached package verifications succeeded."
