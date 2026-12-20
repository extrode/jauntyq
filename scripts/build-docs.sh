#!/usr/bin/env bash
# Builds the docs site using the shared Docs tool (sibling repo: ../docs).
#
# Output: dist/docs-site, which is COMMITTED, not gitignored. .gitignore has
# /dist/* followed by !/dist/docs-site/, so the site is tracked and the rest of
# dist/ is not. Regenerating without committing the result leaves a published
# site that disagrees with the markdown it was built from.
set -euo pipefail
cd "$(dirname "$0")/.."
tool="../docs/src/Docs"
if [ ! -d "$tool" ]; then
  echo "build-docs.sh: the shared Docs tool is not part of this repository; expected a sibling checkout at $tool" >&2
  exit 1
fi
# Only the numbered sections and their assets are public. The top-level files (constitution.md,
# conventions.md) are project rules; staged in, constitution.md sorted first and became the
# site's home page. Staging only 0[0-9]-* and assets makes 00-overview/README.md the home page,
# the same way pare and husk build.
stage=tmp/docs-src
out=tmp/docs-out
rm -rf "$stage" "$out"
mkdir -p "$stage"
cp -R docs/[0-9][0-9]-* docs/assets "$stage"/
dotnet run --project "$tool" -- "$stage" "$out" --site-name jauntyq
echo "jauntyq.extrode.com" > "$out/CNAME"
# Swapped in only after the build succeeded, so a failed build leaves the committed site alone.
rm -rf dist/docs-site
mkdir -p dist
cp -R "$out" dist/docs-site
