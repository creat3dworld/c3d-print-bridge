# 2026.1211.1716-colour-autofix-checklist
Base 2026.1211.1715-visual-bed-failure-ai. Companion dashboard same version.
Colour-failure auto-fix checklist (Marlena Dec 11): send-time remap hold now carries checklist — re-read AMS, shade/Any/duplicate remap, temp-shift to printer holding colour (dashboard), reslice missing colour/material/type, material substitute only if declared compatible (never guessed/mixed), runout duplicate tray named, stale-error/IP rediscover, bed visual recheck, plate-fit rotate/split, queue reorder, purge/prime only in start sequence. New ColourAutofixChecklist.cs pure; AutoRemap appends it to named + Any hold reasons. Existing remap/runout/support/Any behaviour unchanged.
Not compiled in VM (no dotnet) — build/self-test on 3d1PC.
