#!/usr/bin/env bash
# slicer-resolver-harness — run the 2026.1207.0816-slicer-location-detect checks.
# Builds the bridge Release first, then this harness against its DLL.
# Run from the bridge-machine-update dir, or anywhere (paths are relative
# to this script). Exit code 0 = all pass. No printer, no dashboard, no
# network.
set -euo pipefail
cd "$(dirname "$0")/../.."
~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
~/.dotnet/dotnet run -c Release --project harness/slicer-resolver-harness/slicer-resolver-harness.csproj
