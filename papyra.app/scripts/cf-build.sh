#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

if [ "${WORKERS_CI_BRANCH:-main}" = "main" ]; then
  export PUBLIC_SITE_CHANNEL=prod
else
  export PUBLIC_SITE_CHANNEL=dev
  PAPYRA_BUILD_VERSION="$(tr -d '[:space:]' < ../VERSION)-dev.$(git rev-parse --short=7 HEAD)"
  export PAPYRA_BUILD_VERSION
fi

pnpm --filter papyra-web run build:demo
pnpm run build

test -f dist/demo/404.html
test -f dist/_headers

if grep -rl 'fonts\.googleapis\.com\|fonts\.gstatic\.com' dist --include='*.html' --include='*.css'; then
  echo "A third-party font origin is referenced in the built pages."
  exit 1
fi

if [ "$PUBLIC_SITE_CHANNEL" = "dev" ]; then
  grep -q 'name="robots" content="noindex' dist/index.html
  grep -q 'X-Robots-Tag: noindex' dist/_headers
  grep -qx 'Disallow: /' dist/robots.txt
  test ! -e dist/sitemap-index.xml
fi
