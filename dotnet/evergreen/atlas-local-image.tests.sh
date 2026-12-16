#!/usr/bin/env bash
# Tests for atlas-local-image.sh. Each case sources the helper in a fresh bash from a different working directory, with
# a pin file in a temp dir, so nothing depends on the caller's cwd or environment. Run: bash dotnet/evergreen/atlas-local-image.tests.sh
set -u

helper="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/atlas-local-image.sh"
tmp=$(mktemp -d)
trap 'rm -f "$tmp"/*; rmdir "$tmp"' EXIT

good="mongodb/mongodb-atlas-local:9.0.9-20261214T150340Z"
digest="mongodb/mongodb-atlas-local@sha256:$(printf 'a%.0s' $(seq 1 64))"
failed=0

# run_case <pin file> [preset ATLAS_LOCAL_IMAGE; "-" leaves it unset]. Sets rc, out, err, value.
run_case() {
  local pin=$1 preset=${2:--}
  local errfile="$tmp/stderr"
  if [ "$preset" = "-" ]; then
    out=$(cd / && env -u ATLAS_LOCAL_IMAGE ATLAS_LOCAL_IMAGE_FILE="$pin" bash -c 'source "$1" && echo "VALUE=$ATLAS_LOCAL_IMAGE"' _ "$helper" 2>"$errfile")
  else
    out=$(cd / && ATLAS_LOCAL_IMAGE="$preset" ATLAS_LOCAL_IMAGE_FILE="$pin" bash -c 'source "$1" && echo "VALUE=$ATLAS_LOCAL_IMAGE"' _ "$helper" 2>"$errfile")
  fi
  rc=$?
  err=$(cat "$errfile")
  value=$(printf '%s\n' "$out" | sed -n 's/^VALUE=//p')
}

check() { # <name> <condition result 0/1>
  if [ "$2" -eq 0 ]; then echo "PASS $1"; else echo "FAIL $1"; failed=1; fi
}

ok() { [ "$rc" -eq 0 ] && [ "$value" = "$1" ]; echo $?; }
bad() { [ "$rc" -ne 0 ]; echo $?; }

printf '%s\n' "$good" >"$tmp/pin"
run_case "$tmp/pin"
check "1 plain file" "$(ok "$good")"

printf '  %s  \r\n' "$good" >"$tmp/pin"
run_case "$tmp/pin"
check "2 CRLF and spaces" "$(ok "$good")"

printf '%s\n' "mongodb/mongodb-atlas-local:latest" >"$tmp/pin"
run_case "$tmp/pin"
c=1; [ "$rc" -ne 0 ] && [[ $err == *dated* ]] && c=0
check "3 latest rejected, says dated" "$c"

printf '%s\n' "$digest" >"$tmp/pin"
run_case "$tmp/pin"
check "4 digest accepted" "$(ok "$digest")"

: >"$tmp/pin"
run_case "$tmp/pin"
check "5a empty file rejected" "$(bad)"

run_case /nonexistent
check "5b missing file rejected" "$(bad)"

printf '%s\n' "mongodb/mongodb-atlas-local:latest" >"$tmp/pin"
run_case "$tmp/pin" "mongodb/mongodb-atlas-local:latest"
c=1; [ "$rc" -eq 0 ] && [ "$value" = "mongodb/mongodb-atlas-local:latest" ] && [[ $out == *"(environment)"* ]] && c=0
check "6 environment wins, unvalidated" "$c"

printf '%s\n' "$good" >"$tmp/pin"
run_case "$tmp/pin" ""
check "7 empty preset falls back to file" "$(ok "$good")"

exit "$failed"
