#!/bin/bash
set -e
cd "$(dirname "$0")"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export PATH="$HOME/.dotnet:$PATH"
dotnet build -c Release -v q
if [ -f appsettings.local.json ]; then
    cp appsettings.local.json bin/Release/net9.0/appsettings.json
else
    echo "No appsettings.local.json found; using Configuration/appsettings.json (127.0.0.1 defaults)."
fi
mkdir -p bin/Release/net9.0/maps
cp maps/*.att bin/Release/net9.0/maps/ 2>/dev/null || true
cd bin/Release/net9.0
exec ./MuOnlineConsole
