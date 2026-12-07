#!/usr/bin/env bash
# camera-relay-harness — run the 2026.1206.2219-live-feed checks.
# Builds the bridge Release first, then this harness against its DLL.
# Run from the bridge-machine-update dir, or anywhere (paths are relative
# to this script). Exit code 0 = all pass. No printer, no dashboard, no
# network beyond loopback: the MJPEG cases run the real CameraRelay +
# SliceService on 127.0.0.1:18093 against a fake multipart MJPEG server
# and a stub ffmpeg script (fixtures/stub-ffmpeg.sh), never a real
# camera or ffmpeg binary.
set -euo pipefail
cd "$(dirname "$0")/../.."
~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
chmod +x harness/camera-relay-harness/fixtures/stub-ffmpeg.sh
~/.dotnet/dotnet run -c Release --project harness/camera-relay-harness/camera-relay-harness.csproj
