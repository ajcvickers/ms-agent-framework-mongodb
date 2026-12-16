#!/usr/bin/env bash
set -o errexit  # Exit the script with error if any of the commands fail
set -o pipefail # A failing `dotnet test` fails the script even though its output is piped through tee

# TEST_SUITE selects what to run:
#   unit         - every test project with Category!=Integration, on every test target framework; needs no MongoDB.
#   integration  - the unit tests, then Category=Integration, which boots an Atlas Local container per test process
#                  through Testcontainers, so needs Docker. MONGODB_URI must not be set (see MongoTestEnvironment).
TEST_SUITE=${TEST_SUITE:=unit}
BUILD_CONFIGURATION=${BUILD_CONFIGURATION:=Release}

cd "$(dirname "${BASH_SOURCE[0]}")/.."

results_dir="./artifacts/test-results"
# {framework} keeps the per-target-framework runs of one test assembly from overwriting each other's results.
logger_args=(--logger "junit;LogFileName=TEST_{assembly}_{framework}.xml;FailureBodyFormat=Verbose" --logger "console;verbosity=normal")

# `dotnet test` exits 0 when a filter matches no tests, which would turn a typo or a lost trait into a green run.
#
# A run that xUnit could not start is repeated once. On Windows the test projects and frameworks run at once, and a test
# process that is told to stop while xUnit asks it for its assembly info prints "Waiting 10 seconds for foreground threads
# to exit..." after its JSON. xUnit then fails the whole assembly before any test runs ("Test process did not return valid
# JSON"). That says nothing about the tests. Any other failure is a failure, and so is a second one.
run_tests() {
  local output attempt status
  output=$(mktemp)
  for attempt in 1 2; do
    status=0
    # --blame-hang-timeout kills a single test that runs longer than this, so a hung wait can't stall the task.
    # The output is overwritten by the repeat, so the lines of the first run can't fail it.
    dotnet test "$@" --blame-hang-timeout 10m --blame-hang-dump-type none 2>&1 | tee "$output" || status=$?
    if [ "$status" -eq 0 ]; then
      break
    fi
    if [ "$attempt" -eq 1 ] && grep -q "Test process did not return valid JSON" "$output"; then
      echo "warning: xUnit could not start a test process; running the tests once more" >&2
      continue
    fi
    rm -f "$output"
    exit "$status"
  done
  if grep -q "No test matches the given testcase filter" "$output"; then
    rm -f "$output"
    echo "error: a test run matched no tests" >&2
    exit 1
  fi
  rm -f "$output"
}

echo "Building solution ('${BUILD_CONFIGURATION}')"
dotnet clean ./MongoDB.AgentFramework.slnx -c "${BUILD_CONFIGURATION}"
dotnet build ./MongoDB.AgentFramework.slnx -c "${BUILD_CONFIGURATION}"

echo "Running unit tests"
run_tests ./MongoDB.AgentFramework.slnx -c "${BUILD_CONFIGURATION}" --no-build --filter "Category!=Integration" \
  --results-directory "${results_dir}/unit" "${logger_args[@]}"

if [ "$TEST_SUITE" = "integration" ]; then
  # Pins ATLAS_LOCAL_IMAGE (an explicit value wins, else dotnet/atlas-local-image.txt); fails the run if the pin is bad.
  # The unit suite needs no MongoDB, so it never reads the file.
  source ./evergreen/atlas-local-image.sh
  # One target framework: every framework starts its own Atlas Local container and test process, and three of each at once
  # starve the host (whole groups of unrelated tests time out together). The unit tests above run on every framework.
  echo "Running integration tests (net11.0)"
  # Evergreen hosts are ephemeral, so the Testcontainers resource reaper (an extra image pull) isn't needed.
  # AF_TEST_PREWARM_ATLAS starts Atlas Local (and warms its search service) before any test runs: when Atlas Local starts
  # lazily, its cold start is counted against the first tests' 30 s and 60 s timeouts. The unit run above leaves it unset
  # (no Docker).
  TESTCONTAINERS_RYUK_DISABLED=true AF_TEST_PREWARM_ATLAS=1 \
    run_tests ./MongoDB.AgentFramework.slnx -c "${BUILD_CONFIGURATION}" --no-build --framework net11.0 --filter "Category=Integration" \
    --results-directory "${results_dir}/integration" "${logger_args[@]}"
fi
