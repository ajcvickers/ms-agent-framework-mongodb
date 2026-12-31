#!/usr/bin/env bash
# Shell test of run-tests.sh: a run that xUnit could not start is repeated once, and nothing else is. It needs no Docker
# and no real tests: a fake `dotnet` on PATH answers `dotnet test` with the outcomes the cases below name, one per call.
# Local only (no workflow runs it): bash dotnet/evergreen/run-tests.tests.sh
set -u

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

mkdir "$work/bin"
cat > "$work/bin/dotnet" <<'FAKE'
#!/usr/bin/env bash
# dotnet clean and dotnet build succeed. The nth dotnet test does what the nth word of FAKE_OUTCOMES says.
if [ "$1" != "test" ]; then exit 0; fi
calls=$(( $(cat "$FAKE_CALLS" 2>/dev/null || echo 0) + 1 ))
echo "$calls" > "$FAKE_CALLS"
outcome=$(echo "$FAKE_OUTCOMES" | cut -d' ' -f"$calls")
case "$outcome" in
  ok)
    echo "Passed!  - Failed: 0, Passed: 1"; exit 0 ;;
  invalid-json)
    # What xUnit prints when a test process is told to stop while it is asked for its assembly info, together with the line
    # `dotnet test` prints for the target frameworks that were not run, which must not fail the repeated run.
    echo "Catastrophic failure: System.InvalidOperationException: Test process did not return valid JSON (non-object)."
    echo "No test matches the given testcase filter \`Category!=Integration\` in a.dll"
    exit 1 ;;
  fail)
    echo "Failed!  - Failed: 1, Passed: 0"; exit 1 ;;
  nomatch)
    echo "No test matches the given testcase filter \`Category!=Integration\` in a.dll"; exit 0 ;;
esac
echo "fake dotnet: no outcome for call $calls" >&2; exit 99
FAKE
chmod +x "$work/bin/dotnet"

failures=0
# expect <name> <outcomes> <expected exit code> <expected number of dotnet test calls>
expect() {
  local name=$1 outcomes=$2 want_exit=$3 want_calls=$4 exit_code calls
  : > "$work/calls"
  PATH="$work/bin:$PATH" FAKE_CALLS="$work/calls" FAKE_OUTCOMES="$outcomes" TEST_SUITE=unit \
    bash "$here/run-tests.sh" > "$work/out.txt" 2>&1
  exit_code=$?
  calls=$(cat "$work/calls")
  if [ "$exit_code" -eq "$want_exit" ] && [ "$calls" -eq "$want_calls" ]; then
    echo "PASS: $name"
  else
    echo "FAIL: $name (exit $exit_code, wanted $want_exit; $calls dotnet test calls, wanted $want_calls)"
    sed 's/^/    /' "$work/out.txt" | tail -15
    failures=$((failures + 1))
  fi
}

expect "a passing run is not repeated" "ok" 0 1
expect "a run xUnit could not start is repeated once, and a pass the second time passes" "invalid-json ok" 0 2
expect "a run xUnit cannot start twice fails after the one repeat" "invalid-json invalid-json" 1 2
expect "a failing test is not repeated" "fail" 1 1
expect "a run that matched no tests still fails" "nomatch" 1 1
expect "a repeated run that matched no tests still fails" "invalid-json nomatch" 1 2

if [ "$failures" -ne 0 ]; then echo "$failures case(s) failed"; exit 1; fi
echo "run-tests.sh self-test passed."
