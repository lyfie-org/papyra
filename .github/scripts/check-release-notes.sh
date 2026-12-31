#!/usr/bin/env bash
set -euo pipefail

tag="$1"
bump="${2:-patch}"
notes=".github/release-notes/$tag.md"
media=".github/release-notes/media/$tag"

fail() {
  echo "::error::$1 See .github/RELEASE_TEMPLATE.md."
  exit 1
}

if [ ! -f "$notes" ]; then
  previous="$(git describe --tags --abbrev=0 --match 'v*' 2>/dev/null || true)"
  subjects="$(git log ${previous:+"$previous..HEAD"} --no-merges --pretty=%s)"
  if [ "$bump" = patch ] && ! grep -qE '^feat(\([^)]*\))?!?:' <<<"$subjects"; then
    echo "Fix-only patch without written notes: no screenshots needed."
    exit 0
  fi
  fail "Write $notes, with screenshots of what is new, before releasing $tag."
fi

used="$(grep -oE "release-notes/media/${tag//./\\.}/[A-Za-z0-9._-]+" "$notes" | sort -u || true)"
if [ -z "$used" ] && { [ "$bump" != patch ] || grep -qE '^### .*(Highlights|Features)' "$notes"; }; then
  fail "$notes announces something new but shows no screenshot from $media/."
fi
for ref in $used; do
  [ -f ".github/$ref" ] || fail "$notes links to .github/$ref, which is not in the repository."
done
echo "Release notes for $tag: ok"
