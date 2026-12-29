#!/usr/bin/env bash
# Run under the .NET 10 SDK with absolute paths to the built UA and TraceMap DLLs.
set -euo pipefail
ua=${1:?ua.dll}
tm=${2:?tracemap.dll}
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
cd "$root"
sdk=$(dotnet --version)
pin() { printf '{"sdk":{"version":"%s","rollForward":"disable"}}\n' "$1" > "$2/global.json"; }
mkdir bad good
pin 999.0.100 bad
pin "$sdk" good
git init -q -b main seed
echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>' > seed/Sample.csproj
echo 'public record Example(int Value);' > seed/Example.cs
for caller in bad good; do
    expected=0
    if [[ $caller == bad ]]; then
        pin "$sdk" seed
    else
        pin 999.0.100 seed
        expected=1
    fi
    git -C seed add .
    git -C seed -c user.name=Fixture -c user.email=test@example.invalid commit -qm pin
    # A refused UA build never reaches TraceMap. Check its coverage independently.
    (cd "$caller" && dotnet "$tm" scan --repo "$root/seed" --out "$root/direct-$caller" --restore)
    manifest="direct-$caller/scan-manifest.json"
    if [[ $expected == 0 ]]; then
        grep -Eq '"analysisLevel": *"Level1SemanticAnalysis"' "$manifest"
    else
        grep -Eq '"analysisLevel": *"Level1SemanticAnalysisReduced"' "$manifest"
        grep -q MSBuildRegistrationFailed "$manifest"
    fi
    for mode in inplace satellite; do
        id=$caller-$mode
        git clone -q seed "$id/Sample"
        flags=()
        if [[ $mode == satellite ]]; then flags=(--always-worktree --worktree-root "../wt-$id"); fi
        rc=0
        (cd "$caller" && dotnet "$ua" scan-estate --no-fetch --self synthetic --build --index-deps-json \
            --repos-root "../$id" --out "../out-$id" --tracemap "$tm" "${flags[@]}") || rc=$?
        test "$rc" = "$expected"
        result="out-$id/scan-estate.v1.json"
        if [[ $expected == 0 ]]; then
            grep -Eq '"status": *"scanned"' "$result"
            grep -Eq '"analysisLevel": *"Level1SemanticAnalysis"' "out-$id/scans/Sample/scan-manifest.json"
        else
            grep -Eq '"status": *"skipped"' "$result"
            grep -q 'build failed:' "$result"
            ! grep -q 'fresh-by-build' "$result" || exit 1
        fi
    done
done
