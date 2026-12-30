#!/usr/bin/env bash
# Runs Octopus.App.Tests in several short-lived processes instead of one.
#
# A single process leaks MainWindow/ShellView instances across tests, so every TestApp.Fresh() call gets slower
# until the run effectively stalls (hours on CI). Splitting the classes round-robin over N processes bounds the
# leak per process. Every chunk runs even when an earlier one fails; the exit code is non-zero if any chunk failed.
#
# Usage: tools/run-app-tests.sh [-c Release] [-n 8] [--no-build]
set -uo pipefail

config=Release
chunks=8
build=1
while [[ $# -gt 0 ]]; do
    case "$1" in
        -c) config="$2"; shift 2 ;;
        -n) chunks="$2"; shift 2 ;;
        --no-build) build=0; shift ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/tests/Octopus.App.Tests"
if [[ $build -eq 1 ]]; then
    dotnet build "$project" -c "$config" --nologo -v q || exit 1
fi

exe="$project/bin/$config/net11.0/Octopus.App.Tests"
[[ -f "$exe" || -f "$exe.exe" ]] || { echo "test host not found: $exe" >&2; exit 1; }

# while-read instead of mapfile: macOS ships bash 3.2.
classes=()
while IFS= read -r line; do classes+=("$line"); done < <("$exe" -list classes | grep -E '^Octopus\.App\.Tests\.' | tr -d '\r' | sort)
echo "${#classes[@]} test classes in $chunks chunks plus an isolated stress run"

failed=0
run_test_group() {
    local label="$1"
    shift
    echo "::group::$label"
    if ! "$exe" -noColor -longRunning 120 "$@"; then
        echo "$label FAILED"
        failed=1
    fi
    echo "::endgroup::"
}

# The 20-agent workload needs a fresh UI dispatcher and a clean process for its latency and memory measurements.
# Keep the other classes in their original chunks, including when the stress run fails.
stress_class=Octopus.App.Tests.MultiProjectAgentStressTests
for ((chunk = 0; chunk < chunks; chunk++)); do
    args=()
    for ((i = chunk; i < ${#classes[@]}; i += chunks)); do
        if [[ "${classes[$i]}" == "$stress_class" ]]; then
            run_test_group "App tests: multi-project stress" -class "$stress_class"
        else
            args+=(-class "${classes[$i]}")
        fi
    done
    [[ ${#args[@]} -eq 0 ]] && continue
    run_test_group "App tests chunk $((chunk + 1))/$chunks ($(( ${#args[@]} / 2 )) classes)" "${args[@]}"
done

exit $failed
