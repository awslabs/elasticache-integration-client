#!/usr/bin/env bash
# Runs the Node.js live tests of a checkout against a version installed from npm.
#
# Usage: node.sh <tag> <node-dir> <results-dir>
#
# Writes <results-dir>/node-<tag>.log and node-<tag>.failed, which lists one failed test per line.
# Exits with the status of the first command that fails, which is Vitest's when tests fail.
set -euo pipefail

tag=$1
# Absolute, because the script changes directory.
client_dir=$(cd "$2" && pwd)
results=$(cd "$3" && pwd)

package=@aws-sdk/aws-elasticache-integration-client
version=${tag#v}
prefix="$results/node-$tag"
work=$(mktemp -d)

exec > "$prefix.log" 2>&1
trap 'node "$work/list-failed.mjs" "$work/report.json" > "$prefix.failed" 2> /dev/null || true' EXIT

# Lists each failed test as "<file> > <test>", and each file that failed outside a test, such as
# in beforeAll, as "<file>".
cat > "$work/list-failed.mjs" <<'EOF'
import { readFileSync } from "node:fs";
import { relative } from "node:path";

const report = JSON.parse(readFileSync(process.argv[2], "utf8"));
for (const file of report.testResults) {
  const name = relative(process.cwd(), file.name);
  const failed = file.assertionResults.filter((test) => test.status === "failed");
  for (const test of failed) {
    console.log([name, ...test.ancestorTitles, test.title].join(" > "));
  }
  if (file.status === "failed" && failed.length === 0) {
    console.log(name);
  }
}
EOF

# Install the tests' own tool versions from the checkout, and the client from npm.
dev_version() {
  node -p "require(process.argv[1]).devDependencies[process.argv[2]]" "$client_dir/package.json" "$1"
}
cd "$work"
echo '{"private": true, "type": "module"}' > package.json
npm install --no-audit --no-fund --loglevel=error \
  "$package@$version" \
  "vitest@$(dev_version vitest)" \
  "@aws-sdk/client-dynamodb@$(dev_version @aws-sdk/client-dynamodb)"

# Copy only the tests. They import the client from ../../src/index.js, which here re-exports the
# package from npm instead of the client source.
mkdir -p test src
cp -R "$client_dir/test/integ" test/integ
cp "$client_dir/vitest.live.config.ts" .
echo "export * from \"$package\";" > src/index.js

node - "$package" "$version" <<'EOF'
const { readFileSync } = await import("node:fs");
const [packageName, expected] = process.argv.slice(2);
const installed = JSON.parse(readFileSync(`node_modules/${packageName}/package.json`, "utf8")).version;
if (installed !== expected) {
  console.error(`expected ${packageName} ${expected}, got ${installed}`);
  process.exit(1);
}
console.log(`testing ${packageName} ${installed} from node_modules`);
EOF

# The live config fails on a missing cache variable instead of skipping the tests.
npx vitest run --config vitest.live.config.ts \
  --reporter=default --reporter=json --outputFile.json=report.json
