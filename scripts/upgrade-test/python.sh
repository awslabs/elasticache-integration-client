#!/usr/bin/env bash
# Runs the Python live tests of a checkout against a version installed from PyPI.
#
# Usage: python.sh <tag> <python-dir> <results-dir>
#
# Writes <results-dir>/python-<tag>.log and python-<tag>.failed, which lists one failed test per
# line. Exits with the status of the first command that fails, which is pytest's when tests fail.
set -euo pipefail

tag=$1
# Absolute, because the script changes directory.
client_dir=$(cd "$2" && pwd)
results=$(cd "$3" && pwd)

# A tag such as v1.1.0-rc.1 is version 1.1.0rc1 on PyPI.
version=$(sed -E 's/^v//; s/-rc\.([0-9]+)$/rc\1/' <<< "$tag")
prefix="$results/python-$tag"
work=$(mktemp -d)

exec > "$prefix.log" 2>&1
trap 'sed -nE "s/^(FAILED|ERROR) ([^ ]+).*/\2/p" "$prefix.log" > "$prefix.failed"' EXIT

python3 -m venv "$work/venv"
"$work/venv/bin/pip" install --quiet "aws-elasticache-integration-client==$version" pytest

# Copy only the tests and run from outside the checkout. pytest then cannot import the client
# source from the checkout instead of the package from PyPI.
cp -R "$client_dir/tests/integ" "$work/integ"
printf '[pytest]\nmarkers =\n    live: tests against a real ElastiCache cache and DynamoDB table\n' > "$work/pytest.ini"
cd "$work"

"$work/venv/bin/python" - "$version" <<'EOF'
import sys
from importlib.metadata import version

import aws_elasticache_integration_client as client

expected = sys.argv[1]
installed = version("aws-elasticache-integration-client")
if installed != expected or "site-packages" not in client.__file__:
    sys.exit(f"expected {expected} from site-packages, got {installed} from {client.__file__}")
print(f"testing {installed} from {client.__file__}")
EOF

# `-m live` makes a missing cache variable fail the run instead of skipping the tests.
"$work/venv/bin/python" -m pytest -m live -c pytest.ini --rootdir . -p no:cacheprovider -ra --tb=short integ
