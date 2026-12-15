#!/usr/bin/env bash
# Exercise the SDK's argument parser and implicit restore without building the full solution.
set -euo pipefail

tools_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
fixture="$(mktemp -d "$tools_dir/build-safe-test.XXXXXX")"
trap 'rm -rf "$fixture"' EXIT

cat > "$fixture/Build Probe.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup>
        <TargetFramework>net11.0</TargetFramework>
    </PropertyGroup>
</Project>
PROJECT

"$tools_dir/build-safe.sh" "$fixture/Build Probe.csproj" -c Release
if [[ ! -f "$fixture/bin/Release/net11.0/Build Probe.dll" ]]; then
  echo 'Expected the build wrapper to produce a Release assembly.' >&2
  exit 1
fi
