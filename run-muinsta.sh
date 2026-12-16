#!/bin/bash
# One-command launcher for MU Insta. On first run it creates the ignored
# appsettings.local.json from appsettings.muinsta.example.json so you only
# need to edit your Username and Password.
set -e
cd "$(dirname "$0")"

if [ ! -f appsettings.local.json ]; then
    cp appsettings.muinsta.example.json appsettings.local.json
    echo "Created appsettings.local.json from appsettings.muinsta.example.json."
    echo "Edit Username and Password in appsettings.local.json, then run ./run-muinsta.sh again."
    exit 1
fi

if grep -qE 'YOUR_MUINSTA_ACCOUNT|YOUR_MUINSTA_PASSWORD' appsettings.local.json; then
    echo "appsettings.local.json still contains placeholder credentials."
    echo "Edit Username and Password (MU Insta account), then run ./run-muinsta.sh again."
    exit 1
fi

exec ./run-local.sh
