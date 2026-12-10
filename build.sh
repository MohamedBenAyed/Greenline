#!/usr/bin/env bash
# Builds the Pulse engine + extension and produces pulse-<version>.vsix
set -euo pipefail
cd "$(dirname "$0")"

VERSION=$(node -p "require('./extension/package.json').version")

echo "==> Publishing engine (.NET)"
rm -rf extension/engine
dotnet publish engine/src/Pulse.Engine/Pulse.Engine.csproj -c Release -o extension/engine --nologo

echo "==> Building extension (TypeScript)"
cd extension
npm ci --no-audit --no-fund
npm run compile
npx vsce package --out "../pulse-$VERSION.vsix"
cd ..

echo
echo "Done: $(pwd)/pulse-$VERSION.vsix"
echo "Install with:  code --install-extension pulse-$VERSION.vsix"
