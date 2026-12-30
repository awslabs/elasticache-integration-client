#!/usr/bin/env bash
# Runs on the test instance that upgrade-test.yml launches. For each client, runs the live tests
# from the new version's tag against the previous and the new published package, then prints a
# Markdown summary. Exits 1 when the new version fails in any client.
#
# Environment:
#   REPOSITORY_URL    Git URL of the repository that holds the tags.
#   PREVIOUS_VERSION  Tag users upgrade from, for example v1.0.0.
#   NEW_VERSION       Tag users upgrade to, for example v1.1.0-rc.1. Its live tests run on both.
#   CLIENTS           Space-separated clients to test, for example "python". Each needs a script
#                     of the same name in this directory.
#   AWS_REGION, ELASTICACHE_CACHE_HOST, ELASTICACHE_CACHE_NAME, ELASTICACHE_TABLE_NAME
#                     The live test settings that live-ci.yml sets.
set -euo pipefail

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
work=$(mktemp -d)
results="$work/results"
mkdir "$results"

git -c advice.detachedHead=false clone --quiet --depth 1 --branch "$NEW_VERSION" "$REPOSITORY_URL" "$work/tests"

rows=""
details=""
exit_status=0

for client in $CLIENTS; do
  previous_status=0
  new_status=0
  # A script that stops before it lists failed tests leaves these empty.
  touch "$results/$client-$PREVIOUS_VERSION.failed" "$results/$client-$NEW_VERSION.failed"
  echo "Testing $client $PREVIOUS_VERSION" >&2
  "$here/$client.sh" "$PREVIOUS_VERSION" "$work/tests/$client" "$results" || previous_status=$?
  echo "Testing $client $NEW_VERSION" >&2
  "$here/$client.sh" "$NEW_VERSION" "$work/tests/$client" "$results" || new_status=$?

  # A test that fails on both versions points at the environment or the test. One that fails
  # only on the new version is a regression.
  regressions=$(comm -13 \
    <(sort "$results/$client-$PREVIOUS_VERSION.failed") \
    <(sort "$results/$client-$NEW_VERSION.failed") | paste -sd, -)

  previous_result=passed
  new_result=passed
  [ "$previous_status" -eq 0 ] || previous_result=failed
  [ "$new_status" -eq 0 ] || new_result=failed
  rows+="| $client | $previous_result | $new_result | ${regressions:--} |"$'\n'

  if [ "$new_status" -ne 0 ]; then
    exit_status=1
    details+=$'\n'"### $client $NEW_VERSION"$'\n\n```\n'
    details+=$(tail -n 40 "$results/$client-$NEW_VERSION.log")
    details+=$'\n```\n'
  fi
done

cat <<EOF
## Upgrade test: $PREVIOUS_VERSION to $NEW_VERSION

The live tests from $NEW_VERSION ran against each published package.

| Client | $PREVIOUS_VERSION | $NEW_VERSION | Fails only on $NEW_VERSION |
| --- | --- | --- | --- |
$rows$details
EOF

exit "$exit_status"
