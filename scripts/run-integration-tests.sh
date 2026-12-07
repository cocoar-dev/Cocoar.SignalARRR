#!/usr/bin/env bash
# Run integration tests for all available client platforms against the shared IntegrationTestServer.
# Usage:
#   ./scripts/run-integration-tests.sh              # run all available clients
#   ./scripts/run-integration-tests.sh dotnet        # .NET only
#   ./scripts/run-integration-tests.sh swift         # Swift only
#   ./scripts/run-integration-tests.sh typescript    # TypeScript only
#   ./scripts/run-integration-tests.sh kotlin        # Kotlin only
#   ./scripts/run-integration-tests.sh compat        # published .NET and npm clients only

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
TEST_SERVER="$SCRIPT_DIR/test-server.sh"

FILTER="${1:-all}"
FAILED=0

# --- Acquire server ---

echo "=== Acquiring IntegrationTestServer ==="
SERVER_URL=$("$TEST_SERVER" acquire)
export SIGNALARRR_TEST_SERVER_URL="$SERVER_URL"
echo "Server URL: $SERVER_URL"

cleanup() {
    echo ""
    echo "=== Releasing IntegrationTestServer ==="
    "$TEST_SERVER" release || true
}
trap cleanup EXIT

# --- .NET Tests ---

if [ "$FILTER" = "all" ] || [ "$FILTER" = "dotnet" ]; then
    echo ""
    echo "=== Running .NET Integration Tests ==="
    FRAMEWORK_ARG=""
    DOTNET_TEST_FILTER="${DOTNET_TEST_FILTER:-Type!=Performance}"
    if [ -n "${DOTNET_TARGET_FRAMEWORK:-}" ]; then
        FRAMEWORK_ARG="--framework $DOTNET_TARGET_FRAMEWORK"
        echo "Target framework: $DOTNET_TARGET_FRAMEWORK"
    fi
    echo "Test filter: $DOTNET_TEST_FILTER"
    if dotnet test "$REPO_ROOT/src/tests/Cocoar.SignalARRR.IntegrationTests" \
        -c Release --verbosity quiet --filter "$DOTNET_TEST_FILTER" $FRAMEWORK_ARG; then
        echo ".NET tests: PASSED"
    else
        echo ".NET tests: FAILED"
        FAILED=1
    fi
fi

# --- Swift Tests ---

if [ "$FILTER" = "all" ] || [ "$FILTER" = "swift" ]; then
    if command -v swift &>/dev/null; then
        echo ""
        echo "=== Running Swift Integration Tests ==="
        if (cd "$REPO_ROOT" && swift test --filter Integration); then
            echo "Swift tests: PASSED"
        else
            echo "Swift tests: FAILED"
            FAILED=1
        fi
    else
        echo ""
        echo "=== Skipping Swift Tests (swift not available) ==="
    fi
fi

# --- TypeScript Tests ---

if [ "$FILTER" = "all" ] || [ "$FILTER" = "typescript" ]; then
    TS_DIR="$REPO_ROOT/src/Cocoar.SignalARRR.Typescript"
    if [ -f "$TS_DIR/package.json" ] && [ -d "$TS_DIR/tests" ]; then
        echo ""
        echo "=== Running TypeScript Integration Tests ==="
        if (cd "$TS_DIR" && npm test); then
            echo "TypeScript tests: PASSED"
        else
            echo "TypeScript tests: FAILED"
            FAILED=1
        fi
    else
        echo ""
        echo "=== Skipping TypeScript Tests (no test directory) ==="
    fi
fi

# --- Kotlin Tests ---

if [ "$FILTER" = "all" ] || [ "$FILTER" = "kotlin" ]; then
    KOTLIN_DIR="$REPO_ROOT/src/Cocoar.SignalARRR.Kotlin"
    if [ -f "$KOTLIN_DIR/gradlew" ] && { command -v java &>/dev/null || [ -n "${JAVA_HOME:-}" ]; }; then
        echo ""
        echo "=== Running Kotlin Integration Tests ==="
        if (cd "$KOTLIN_DIR" && ./gradlew :signalarrr-integration-tests:test --console=plain -q); then
            echo "Kotlin tests: PASSED"
        else
            echo "Kotlin tests: FAILED"
            FAILED=1
        fi
    else
        echo ""
        echo "=== Skipping Kotlin Tests (no JDK available) ==="
    fi
fi

# --- Compatibility: published clients against this server ---
# The last published .NET and npm clients (pinned in src/tests/compat) must keep working against a
# newer server: apps from the app stores update late. See src/tests/compat/README.md.

if [ "$FILTER" = "all" ] || [ "$FILTER" = "compat" ]; then
    COMPAT_DIR="$REPO_ROOT/src/tests/compat"

    echo ""
    echo "=== Running compatibility tests: published .NET client ==="
    COMPAT_FRAMEWORK_ARG=""
    if [ -n "${DOTNET_TARGET_FRAMEWORK:-}" ]; then
        COMPAT_FRAMEWORK_ARG="--framework $DOTNET_TARGET_FRAMEWORK"
    fi
    if dotnet restore "$COMPAT_DIR/dotnet" --locked-mode --verbosity quiet \
        && dotnet test "$COMPAT_DIR/dotnet" -c Release --no-restore --verbosity quiet $COMPAT_FRAMEWORK_ARG; then
        echo "Compatibility (.NET): PASSED"
    else
        echo "Compatibility (.NET): FAILED"
        FAILED=1
    fi

    echo ""
    echo "=== Running compatibility tests: published npm client ==="
    # --ignore-scripts: the package's postinstall copies agent skills, which has no place here.
    if (cd "$COMPAT_DIR/typescript" && npm ci --ignore-scripts --no-audit --no-fund && npm test); then
        echo "Compatibility (npm): PASSED"
    else
        echo "Compatibility (npm): FAILED"
        FAILED=1
    fi
fi

# --- Summary ---

echo ""
if [ $FAILED -eq 0 ]; then
    echo "=== All tests PASSED ==="
else
    echo "=== Some tests FAILED ==="
    exit 1
fi
