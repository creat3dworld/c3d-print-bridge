# 2026.1203.1794-colormatch — Changes (bridge)

**Base:** the live 1793-bedstate-ip tree (commit 9183378).
**Scope: one fix** — the auto-remap color match (Marlena, Dec 3,
2026): a red is a red whatever the shade, and when several
shades of the same color are loaded the file's exact shade
wins. **Bridge-only — no dashboard change, no wire change,
no renamed wire names.** **Stage only — do NOT install on
the PC while a print is running.** The bridge grabs this
version via its auto-updater / Get updates when the
printers are idle.

## The problem (live, Dec 3, 19:31 EST)

The Gift Wrap Cutter job farm_1796344002_7625 (X2D, PLA Red)
was refused by the 1792 auto-remap: "filament position 0
(PLA #C12E1F) has no live AMS tray holding it." The live
X2D tray A1 held PLA #FF0000. Both are red PLA — but 1792
matched color by the dashboard's exact-hex table (§F.3,
8 entries) and neither #C12E1F nor #FF0000 is in it, so
both resolved to "no name" and the only remaining match
was exact-hex equality. C12E1F ≠ FF0000, so the job held.
That violates Marlena's standing rule: "FILAMENT COLORS
GROUP BY COLOR NAME — BRAND DOESN'T MATTER. Like colors
are one option."

## The fix (two parts, one file: AutoRemap.cs)

1. **Hue-derived color names.** `ColorNameForHex` still
   checks the exact §F.3 table first, then falls back to
   `ColorNameByHue`, which resolves an unmapped hex to one
   of the SAME four table names (Red, Blue, Black, White)
   when it falls clearly inside that color's hue /
   lightness range. Red is hue ≤ 15° or ≥ 345°; Blue is
   200–260°; near-black (max channel ≤ 40) is Black;
   near-white (lightness ≥ 225) is White — all only when
   saturated enough (HSV saturation ≥ 0.35) and, for
   chromatic colors, lightness 15–200 (a pale red is pink,
   not red; a near-black red is black in all but name).
   Hues outside the four names (green, yellow, orange,
   purple, pink) stay unmapped and match only an exactly
   equal hex — no invented names, no nearest color.
2. **Tiered preference** (Marlena, Dec 3, 20:03 — refined
   while this build was in flight). The match is now two
   passes, not flat: FIRST exact material + exact shade
   (the head the file specifies), THEN exact material +
   same color name in any shade (the next best). A claimed
   tray wins among matches of its own tier, but an
   exact-shade tray elsewhere beats a same-name claim.
   NEVER a different color name, NEVER a different
   material. The 1792 flat first-match scan would have
   taken the first red tray in slot order whatever its
   shade; 1794 takes the file's exact shade when one is
   loaded.

## Verification

- dotnet build -c Release (live src + staged 1794 tree):
  **0 warnings / 0 errors.**
- Auto-remap harness: **74/74** (45 carried over from
  1792 + 17 new §D hue cases + 12 new §E tier cases,
  incl. all five of Marlena's tier cases: exact shade
  beats same-name shade, only same-name present picks it,
  PLA red beats PETG red, only PETG red holds, only PLA
  blue holds; plus claim-vs-exact interactions, exact
  black beating table-name black, two red shades each
  getting their exact tray, and two red shades sharing
  one tray). One harness-caught issue fixed before
  shipping: the D17 end-to-end assertion expected a
  TrayMap for a single-position remap, but TryAutoRemap
  returns the tray INDEX with a null map by design for
  one used position (same convention as C9) — the
  implementation was right, the test was wrong.
- Plate harness: **164/164.** Updater harness: **38/38.**
  Bed-clear harness: **92/92.**
- Contract check vs dashboard 0328 (live bridge tree):
  **32/32 PASS.** Vs dashboard 0329: **32/32 PASS.**
- Duplicate-definition scan: each new method
  (ColorNameByHue, ColorsMatchExact, ColorsMatchByName)
  defined exactly once. Placeholder scan: clean.
- The plate, updater, and bed-clear harnesses only
  needed their version pins moved 1793 → 1794 (one
  ParseVersion core assertion, the staged-tree path,
  the HintPath); no behavior change in any of them.

## Deploy

**Stage only — do NOT install while a print is running.**
Deploy via the bridge's own Get updates when the printers
are idle (auto-update is ON by default; the updater
installs in place from the running bridge's own folder).
After the deploy, the queued Gift Wrap Cutter job should
send on the X2D's A1 (PLA #FF0000 serves the file's PLA
#C12E1F at tier 2 — same material, same color name) with
no re-slice, and any future job whose exact shade is
loaded takes that tray first.
