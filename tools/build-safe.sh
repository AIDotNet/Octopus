#!/usr/bin/env bash
# Build Octopus on a memory-constrained machine (for example 8 GB RAM with many cores).
# `dotnet build Octopus.slnx` otherwise starts one MSBuild node per CPU, keeps Roslyn compiler servers alive, and can
# exhaust the machine. Usage:
#   tools/build-safe.sh                          # whole Octopus.slnx, single node
#   tools/build-safe.sh tests/Octopus.Cli.Tests  # one project and its references
#   tools/build-safe.sh tests/Octopus.Cli.Tests -c Release
# Let build restore implicitly so build-only arguments never reach the restore CLI.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1
export MSBUILDNODECOUNT=1

# Drop stale VBCSCompiler / MSBuild worker servers so their cached compilations do not hold memory between runs.
dotnet build-server shutdown >/dev/null 2>&1 || true

common=(-m:1 -nr:false -p:BuildInParallel=false -p:UseSharedCompilation=false --nologo -v:minimal)

target="${1:-Octopus.slnx}"
if [[ $# -gt 0 ]]; then shift; fi

dotnet build "$target" "${common[@]}" "$@"
