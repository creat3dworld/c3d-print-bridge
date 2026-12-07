#!/usr/bin/env bash
# Fake ffmpeg for the camera-relay harness: prints canned JPEG frames to
# stdout forever (frame1 + frame2, one pair every 0.2 s), ignoring all
# arguments. The relay's ffmpeg source re-frames concatenated JPEG
# stdout, so this proves the Bambu path without a printer or a real
# ffmpeg binary. Records its PID in $C3D_RELAY_STUB_PID_FILE so the
# harness can prove the relay kills it when the last viewer leaves.
DIR="$(dirname "$0")"
if [ -n "${C3D_RELAY_STUB_PID_FILE:-}" ]; then
  echo $$ > "$C3D_RELAY_STUB_PID_FILE"
fi
while true; do
  cat "$DIR/frame1.jpg" "$DIR/frame2.jpg"
  sleep 0.2
done
