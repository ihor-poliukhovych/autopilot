#!/usr/bin/env bash
# Fails when a jq filter of the `report` job in release.yml does not compile or selects the wrong jobs.
set -eu
dir="$(cd "$(dirname "$0")" && pwd)"
sample='{"jobs":[
 {"name":"test (windows-latest)","conclusion":"failure"},
 {"name":"test (ubuntu-latest)","conclusion":"success"},
 {"name":"test (macos-latest)","conclusion":"failure"},
 {"name":"report","conclusion":"success"}]}'

failed=$(echo "$sample" | jq -r -f "$dir/failed-test-jobs.jq")
[ "$failed" = $'test (windows-latest)\ntest (macos-latest)' ] || { echo "failed-test-jobs.jq selected: '$failed'"; exit 1; }

passed=$(echo "$sample" | jq -r -f "$dir/passed-test-jobs-count.jq")
[ "$passed" = "1" ] || { echo "passed-test-jobs-count.jq returned: '$passed'"; exit 1; }
echo "report filters ok"
