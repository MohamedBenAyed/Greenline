#!/usr/bin/env bash
# Builds the Greenline engine + extension and produces greenline-<version>.vsix
set -euo pipefail
cd "$(dirname "$0")"

VERSION=$(node -p "require('./extension/package.json').version")

echo "==> Publishing engine (.NET)"
rm -rf extension/engine
dotnet publish engine/src/Greenline.Engine/Greenline.Engine.csproj -c Release -o extension/engine --nologo

echo "==> Building extension (TypeScript)"
cd extension
npm ci --no-audit --no-fund
npm run compile
npx vsce package --out "../greenline-$VERSION.vsix"
cd ..

echo
echo "Done: $(pwd)/greenline-$VERSION.vsix"
echo "Install with:  code --install-extension greenline-$VERSION.vsix"
