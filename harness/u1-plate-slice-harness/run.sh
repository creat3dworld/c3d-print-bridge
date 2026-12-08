#!/usr/bin/env bash
# u1-plate-slice-harness — run the U1 plate-slice checks.
# Builds the bridge Release first (no-op when up to date), then this harness
# against its DLL. Run from the bridge-machine-update dir, or anywhere (paths
# are relative to this script). Exit code 0 = all pass. No printer, no live
# dashboard, no 3d1PC, no Orca binary — the live end-to-end Orca run on the
# shop PC is still owed.
set -euo pipefail
cd "$(dirname "$0")/../.."
~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
~/.dotnet/dotnet build -c Release harness/u1-plate-slice-harness/u1-plate-slice-harness.csproj
# The bridge DLL's runtime deps (MQTTnet, BouncyCastle, Renci.SshNet, ...)
# live next to it; copy them beside the harness exe so any code path that
# touches them resolves. The bridge tree itself is never modified.
cp src/C3DBridge/bin/Release/net8.0-windows/*.dll harness/u1-plate-slice-harness/bin/Release/net8.0-windows/ 2>/dev/null || true
~/.dotnet/dotnet harness/u1-plate-slice-harness/bin/Release/net8.0-windows/u1-plate-slice-harness.dll
