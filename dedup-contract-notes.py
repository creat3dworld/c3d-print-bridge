#!/usr/bin/env python3
"""Deduplicate the version paragraphs the contract scripts appended to
CONTRACT.json notes fields. The notes-append in the V2a/V2b scripts was
not idempotent (it appended on every run), so a paragraph can appear
2-3 times in a row. This keeps the first occurrence and drops the
later ones, preserving all other text. Run against BOTH copies."""
import json, re, sys

# (endpoint key, field, paragraph start, paragraph end) — the end
# marker is the last phrase of the paragraph, inclusive.
PARAS = [
    ("POST /wp-json/c3d-shipping/v1/bridge/status", "notes",
     "2026.1207.1933-telemetry-setup-tray (bridge, §F.37–§F.46):",
     "(see §D.1)."),
    ("POST /wp-json/c3d-shipping/v1/bridge/status", "notes",
     "2026.1207.1905-offline-queue-spool-batch (bridge, §F.27–§F.36):",
     "(see §D.1)."),
    ("POST /wp-json/c3d-shipping/v1/farm/job-report", "notes",
     "2026.1207.1933-telemetry-setup-tray (bridge, §F.43):",
     "which reports 'finished'."),
]

def dedup(path):
    c = json.load(open(path))
    changed = False
    for key, field, start, end in PARAS:
        notes = c["endpoints"][key].get(field, "")
        pat = re.compile(re.escape(start) + r".*?" + re.escape(end), re.DOTALL)
        matches = list(pat.finditer(notes))
        if len(matches) <= 1:
            continue
        # Drop occurrences 2..n, keeping everything else in place.
        out = notes
        for m in reversed(matches[1:]):
            out = out[:m.start()] + out[m.end():]
        c["endpoints"][key][field] = out
        changed = True
        print(f"{path}: dropped {len(matches) - 1} duplicate(s) of '{start[:40]}...'")
    if changed:
        json.dump(c, open(path, "w"), indent=1, ensure_ascii=False)
        open(path, "a").write("\n")
    else:
        print(f"{path}: no duplicates")

for p in sys.argv[1:]:
    dedup(p)
