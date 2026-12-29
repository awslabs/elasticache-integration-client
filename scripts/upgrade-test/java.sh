#!/usr/bin/env bash
# Runs the Java live tests of a checkout against a version installed from Maven Central.
#
# Usage: java.sh <tag> <java-dir> <results-dir>
#
# Writes <results-dir>/java-<tag>.log and java-<tag>.failed, which lists one failed test per line.
# Exits with the status of the first command that fails, which is Gradle's when tests fail.
set -euo pipefail

tag=$1
# Absolute, because the script changes directory.
client_dir=$(cd "$2" && pwd)
results=$(cd "$3" && pwd)

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
version=${tag#v}
prefix="$results/java-$tag"
work=$(mktemp -d)

exec > "$prefix.log" 2>&1
# Gradle prints "<class> > <test> FAILED" for each failed test, and "> Task :test FAILED" once.
trap 'sed -nE "/^> Task /!s/^(.+) FAILED$/\1/p" "$prefix.log" > "$prefix.failed"' EXIT

# Use the AWS SDK version of the checkout's own build, so both client versions run on one SDK.
aws_sdk_version=$(sed -nE 's/.*awssdk:bom:.*getOrElse\("([^"]+)"\).*/\1/p' "$client_dir/build.gradle.kts" | head -n 1)
if [ -z "$aws_sdk_version" ]; then
  echo "found no AWS SDK BOM version in $client_dir/build.gradle.kts"
  exit 1
fi

# Build from a copy of the test project, so the checkout's own build cannot add the client source.
cp -R "$here/java" "$work/project"
cd "$work/project"
"$client_dir/gradlew" --no-daemon --console=plain test \
  -PclientVersion="$version" \
  -PliveTestDir="$client_dir/src/liveTest/java" \
  -PawsSdkVersion="$aws_sdk_version"
