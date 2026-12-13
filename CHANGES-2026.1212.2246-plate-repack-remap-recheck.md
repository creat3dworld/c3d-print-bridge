# 2026.1212.2246-plate-repack-remap-recheck
Plate too big (Marlena Dec 12, 22:40 EST): slice on the printer's model — software resizes plate to that model.
- Bridge: printable_area validated/resized to target bed (P2S/X2D 256x256, U1 270x270) in job-local printer preset; source plate union > bed repacks individual objects (shelf pack, 90° rotation, spacing) onto target bed, verified bounds, then slices. slice_plate_too_big only after repack fails, exact reason with scale % / U1 shift candidate. Never silently scales. Fixed 3MF transform translation slots t[9]/t[10].
- Dashboard: auto-remap holds recognized/rechecked against fresh live AMS (PETG Green loaded clears hold, shift if another printer holds it, dispatch same pass); stale AMS never clears. Fit ladder repack-aware, shifts to fitting bed (U1 first), slicer follows target model.
Checks: contract 51/51, version-sync PASS, PHP lint clean, dotnet Release 0 errors, auto-arrange harness 47/47, dashboard pure-logic 26/26.
Honest: not live-proven; shelf pack not optimal; no silent scaling.
