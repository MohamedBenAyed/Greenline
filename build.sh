#!/usr/bin/env bash
# Builds the Greenline engine + extension and produces greenline-<version>.vsix
set -euo pipefail
cd "$(dirname "$0")"

VERSION=$(node -p "require('./extension/package.json').version")

echo "==> Publishing engine (.NET)"
rm -rf extension/engine
dotnet publish engine/src/Greenline.Engine/Greenline.Engine.csproj -c Release -o extension/engine --nologo

echo "==> Building extension (TypeScript)"
# The Marketplace page shows the extension folder's README and CHANGELOG.
cp README.md CHANGELOG.md extension/
cd extension
npm ci --no-audit --no-fund
npm run compile
# GREENLINE_PRERELEASE=1 marks the package as a Marketplace pre-release.
npx vsce package ${GREENLINE_PRERELEASE:+--pre-release} --out "../greenline-$VERSION.vsix"
cd ..

echo
echo "Done: $(pwd)/greenline-$VERSION.vsix"
echo "Install with:  code --install-extension greenline-$VERSION.vsix"
