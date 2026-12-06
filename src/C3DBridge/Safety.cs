// C3D Print Bridge — start-time safety interlock.
//
// This is deliberately NOT a decision engine. The dashboard decides
// whether a job may start (its safety_verdict) and assigns the
// printer. The bridge only re-checks the live facts immediately
// before forwarding the start command, and REFUSES when the facts
// have changed since the dashboard's verdict:
//
//   (a) the dashboard verdict must be "ready";
//   (b) the printer must currently be idle (not printing);
//   (c) when the printer reports AMS material/color, they must not
//       CONTRADICT the job's requirements. Material compares on the
//       normalized base (Safety.MaterialsMatch — mirrors the
//       dashboard's ams_material_base, 0285: "PLA SnapSpeed"
//       matches a job asking for "PLA"; "PLA-CF" stays distinct).
//       Color compares by name or hex. A name versus a hex color
//       value is incomparable, not a contradiction — the dashboard's
//       verdict stands there.
//
// Bed-empty is NOT re-verified here: the bridge cannot see the bed
// (no vision analysis — that is deliberately out of scope for this
// thin relay). The dashboard's verdict already covers the bed via
// camera snapshot + owner confirmation, and the bridge never claims
// a bed is empty on its own. A refusal reports its reason; it never
// silently picks another printer or reschedules anything.

namespace C3DBridge;

public static class Safety
{
    /// <summary>Returns null when the start may be forwarded, or a
    /// human-readable refusal reason when it must not.
    /// GATE TOGGLES (2026.1126.1770-gate-toggles): the job's
    /// toggles (DashboardJob.GateToggles, all-true unless the
    /// job was built with toggles set) skip the matching
    /// refusal — `ams` false skips the AMS material/color
    /// refusals below, `printer_live` false skips the idle
    /// refusal — and the skipped gate is logged with the exact
    /// bypass line, so a bypass is always visible in the
    /// bridge log. The dashboard verdict check ("ready") is
    /// never toggled: a job the dashboard did not clear never
    /// starts. (On the wire, bridge/jobs serves no
    /// gate_toggles, so a Worker job always carries all gates
    /// ON in production; the farm path — FarmPoller — is where
    /// the toggles bite. The gate-awareness here is proven by
    /// the gate-toggles harness.)</summary>
    public static string? InterlockRefusal(DashboardJob job, PrinterStatus live)
    {
        if (!string.Equals(job.SafetyVerdict, "ready", StringComparison.OrdinalIgnoreCase))
            return $"Dashboard safety verdict is '{job.SafetyVerdict}', not 'ready'; start refused.";

        var gates = job.GateToggles;
        if (!gates.PrinterLive)
        {
            Program.Log("gate bypassed by dashboard toggle: printer_live");
        }
        else if (!string.Equals(live.State, "idle", StringComparison.OrdinalIgnoreCase))
            return $"Printer '{live.Name}' is currently '{live.State}', not idle; start refused.";

        if (!gates.Ams)
        {
            Program.Log("gate bypassed by dashboard toggle: ams");
            return null;
        }

        if (live.Ams.Known)
        {
            if (!string.IsNullOrWhiteSpace(job.Material) &&
                !string.IsNullOrWhiteSpace(live.Ams.Material) &&
                !MaterialsMatch(job.Material, live.Ams.Material))
                return $"AMS material changed since the dashboard verdict: printer reports '{live.Ams.Material}', job needs '{job.Material}'; start refused.";

            // Color: refuse ONLY on a proven contradiction — both
            // sides comparable and different. A name ("Black") versus
            // a hex value ("000000") is NOT comparable, so it is NOT
            // a contradiction: the dashboard's verdict stands and
            // the bridge does not second-guess what it cannot
            // compare. (The dashboard itself follows the same rule:
            // a mismatch is only reported when both sides are known
            // in a comparable form.)
            if (!string.IsNullOrWhiteSpace(job.Color) &&
                !string.IsNullOrWhiteSpace(live.Ams.Color) &&
                ColorsContradict(job.Color, live.Ams.Color))
                return $"AMS color changed since the dashboard verdict: printer reports '{live.Ams.Color}', job needs '{job.Color}'; start refused.";
        }

        return null;
    }

    /// <summary>AMS MATERIAL NORMALIZATION (2026.1126.1769-ams-
    /// material-normalization): the base material of a reported
    /// filament name, mirroring C3D_Farm::ams_material_base()
    /// (dashboard 0285) exactly. Trim; split on whitespace and
    /// take the FIRST token; lowercase it; if it is a known base,
    /// return the canonical base name; otherwise return the
    /// trimmed original unchanged — unknown materials are never
    /// guessed. So "PLA SnapSpeed" / "PLA Matte" → "PLA",
    /// "PETG HF" → "PETG", "ASA Aero" → "ASA", "TPU 95A" →
    /// "TPU". Hyphenated materials stay distinct: "PLA-CF" →
    /// "PLA-CF" (its first token is not a known base), so it
    /// never matches a job asking for "PLA".</summary>
    public static string AmsMaterialBase(string? material)
    {
        var m = (material ?? "").Trim();
        if (m.Length == 0)
            return "";
        // Split on whitespace (the C# equivalent of the PHP
        // preg_split('/\s+/', $m)); the trimmed string is
        // non-empty, so there is always a first token.
        var first = m.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        return first switch
        {
            "pla" => "PLA",
            "petg" => "PETG",
            "abs" => "ABS",
            "asa" => "ASA",
            "tpu" => "TPU",
            "pc" => "PC",
            "pa" => "PA",
            "nylon" => "Nylon",
            "hips" => "HIPS",
            "pva" => "PVA",
            "pvb" => "PVB",
            "pp" => "PP",
            "pet" => "PET",
            _ => m,
        };
    }

    /// <summary>True when two material names name the same base
    /// material (AmsMaterialBase on both sides, compared
    /// case-insensitively). Unknown materials therefore keep the
    /// old plain-equality behavior ("PEEK" matches "PEEK",
    /// "PEEK" does not match "PEEK-CF"). This is the one
    /// comparison every AMS gate uses — the safety-report
    /// verdict, the start-time checks, the Worker interlock,
    /// and the pre-send tray/aux checks — so the bridge and
    /// the dashboard can never disagree about a material
    /// again.</summary>
    public static bool MaterialsMatch(string? a, string? b) =>
        string.Equals(AmsMaterialBase(a), AmsMaterialBase(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>LIVE-COLOR RESLICE (2026.1126.1771-live-color-
    /// reslice, Marlena Nov 26 2026): the toolhead that RIGHT
    /// NOW holds the job's material+color, from the printer's
    /// live slot report — never a stored mapping, never a
    /// fixed color-to-head table. Colors change heads
    /// regularly (she swaps filaments), so every tool/color
    /// decision reads this live state. Both the material AND
    /// the color must be known on the job side: unknown on
    /// either side reads as null, never a guess (the same
    /// rule as the dashboard's target_tool_for_slice, which
    /// refuses to resolve a tool from a material-only match).
    /// Material compares on the normalized base
    /// (MaterialsMatch — "PLA SnapSpeed" matches a job asking
    /// for "PLA", "PLA-CF" stays distinct); color compares
    /// name vs name, hex vs hex, AND name vs hex through
    /// ColorHexForName (the dashboard 0221 rule: a name that
    /// resolves to a hex IS comparable with that hex — without
    /// it a "Black" job never matched a slot reporting 161616,
    /// so the live head always read null for named-color jobs
    /// and the 1778 Bambu plate remap could never fire). A
    /// name with no mapped hex versus a hex is still
    /// incomparable and never matches. QUEUE-CLEARING
    /// (2026.1206.1803, item 2): both sides also resolve to a
    /// colour NAME through AutoRemap.ColorNameForHex, so an
    /// off-table live shade (U1 white E2DEDB) still matches
    /// the job's named colour. Slot ids are 0-based
    /// tool indices (contract §F.3) on every printer — U1
    /// toolheads and Bambu AMS trays alike — so the returned
    /// index is the head to re-slice for on either brand.
    /// First match wins when two heads hold the same filament.
    /// Null when no live slot matches, the printer reports no
    /// slots, or a slot id is not an integer: the color lives
    /// on NO head, so nothing is sliced for a wrong head.
    /// The safety GATES do not use this resolution: they keep
    /// ColorsMatch / ColorsContradict, where a name versus a
    /// hex is incomparable, never a refusal — the slicer's own
    /// filament_colour hex (e.g. Bambu black #000000) is NOT
    /// the printer-reported hex for the same color, so the
    /// table must never be applied to slicer-declared colors.
    /// The lookup and the gates deliberately differ here; see
    /// the 1778 SPEC §2.</summary>
    public static int? LiveHeadForJob(string? material, string? color, PrinterStatus live)
    {
        if (string.IsNullOrWhiteSpace(material) || string.IsNullOrWhiteSpace(color))
            return null;
        var slots = live.Ams?.Slots;
        if (slots is null || slots.Count == 0)
            return null;
        foreach (var slot in slots)
        {
            if (!int.TryParse((slot.Slot ?? "").Trim(), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var idx))
                continue;
            // U1 STALE-RFID HARDENING (2026.1206.1808-
            // u1-rfid-hardening): a stale slot never matches
            // — its material+colour are cleared to "" (so
            // the blank checks below would skip it anyway),
            // but the explicit skip means a stale slot can
            // never match even if a future change stops
            // clearing it. A job needing its filament finds
            // no live head here and holds, naming the
            // conflict through the duplicate-claim
            // disagreement channel (ams.detail).
            if (slot.Stale)
                continue;
            if (string.IsNullOrWhiteSpace(slot.Material) || string.IsNullOrWhiteSpace(slot.Color))
                continue;
            if (MaterialsMatch(material, slot.Material) && ColorsMatchForLiveHead(color, slot.Color))
                return idx;
        }
        return null;
    }

    /// <summary>Color-name to hex map, verbatim mirror of the
    /// dashboard's C3D_Farm::ams_color_hex_for_name (2026.1119.
    /// 0221): jobs carry color NAMES (Black, White, Red, Blue)
    /// while the printers report slot colors as HEX (the
    /// printer's own tray_color). The four hexes are the ones
    /// the printers actually reported in the Nov 20 [debug-out]
    /// status push (P2S PETG 161616 / FFFFFF, X2D PLA DE4343 /
    /// 0A2989) — never invented. Names with no printer-reported
    /// hex (Pink, Grey, Translucent Teal) stay unmapped: an
    /// unmapped name versus a hex is still incomparable,
    /// exactly as before. Returns the 6-digit hex (uppercase,
    /// no '#') or null when unmapped. Used ONLY by
    /// ColorsMatchForLiveHead (the live-head lookup).</summary>
    public static string? ColorHexForName(string name)
    {
        var key = (name ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "black" => "161616",
            "white" => "FFFFFF",
            "red" => "DE4343",
            "blue" => "0A2989",
            _ => null,
        };
    }

    /// <summary>Color comparison for the LIVE-HEAD LOOKUP
    /// ONLY (LiveHeadForJob): ColorsMatch, plus the dashboard
    /// 0221 name-to-hex resolution — a name that resolves to
    /// a hex (ColorHexForName) matches that hex. An unmapped
    /// name versus a hex is incomparable and never matches
    /// (the same as ColorsMatch). QUEUE-CLEARING
    /// (2026.1206.1803, item 2): BOTH sides also resolve to a
    /// colour NAME through AutoRemap.ColorNameForHex — the
    /// same table the dashboard uses, exact hex first, hue
    /// fallback second — so a live tray reporting an off-table
    /// shade still matches the job's named colour (the U1's
    /// live white is E2DEDB, not the table's FFFFFF, so the
    /// lookup returned null and the in-memory G-code tool
    /// remap never fired). A hex that resolves to no name
    /// still matches only its exact hex, exactly as before.
    /// The safety gates do NOT use this: they keep
    /// ColorsMatch / ColorsContradict, where a name versus a
    /// hex is incomparable, never a refusal.</summary>
    internal static bool ColorsMatchForLiveHead(string wanted, string actual)
    {
        if (ColorsMatch(wanted, actual))
            return true;
        var wHex = TryHex(wanted);
        var aHex = TryHex(actual);
        // One side a hex, the other a name that resolves to a
        // hex: comparable, match when equal.
        if (wHex is not null && aHex is null)
        {
            var resolved = ColorHexForName(actual);
            if (resolved is not null &&
                string.Equals(wHex, resolved, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        if (wHex is null && aHex is not null)
        {
            var resolved = ColorHexForName(wanted);
            if (resolved is not null &&
                string.Equals(aHex, resolved, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        // Name resolution both ways (2026.1206.1803): a side
        // counts as the colour name ColorNameForHex gives it
        // (a hex) or as itself when it IS a table name; two
        // sides with the same name match whatever the shade.
        var wName = ColorNameForValue(wanted);
        var aName = ColorNameForValue(actual);
        return wName is not null && aName is not null &&
            string.Equals(wName, aName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The colour NAME a value stands for in the
    /// live-head lookup: a hex resolves through
    /// AutoRemap.ColorNameForHex (exact table, then hue);
    /// a value that IS one of the table's names counts as
    /// that name; anything else (an unmapped hex, an unknown
    /// name) has no name here. Null means the value cannot
    /// be named, never a guessed name. QUEUE-CLEARING
    /// (2026.1206.1803, item 4): "green" counts too — the
    /// green hue sector names green hexes (U1 live PETG
    /// #1B5E20), so a job wanting green PETG can match one;
    /// before this build a Green job matched nothing at all
    /// (the name had no hex mapping and no hue sector).</summary>
    internal static string? ColorNameForValue(string value)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0)
            return null;
        if (TryHex(v) is not null)
        {
            // Only a 6-digit hex is namable: an 8-digit
            // RRGGBBAA value is a different wire shape, and
            // the 1771 pin keeps name-vs-8-digit-hex
            // incomparable (a name never matches it, however
            // black its RGB looks — "Black" vs "000000FF" is
            // null, while hex-vs-hex still ignores the alpha).
            // The U1's E2DEDB is 6-digit, so the 1803 fix
            // still resolves it.
            var bare = v.TrimStart('#');
            if (bare.Length == 6)
                return AutoRemap.ColorNameForHex(v);
            return null;
        }
        return v.ToLowerInvariant() switch
        {
            "red" => "Red",
            "blue" => "Blue",
            "black" => "Black",
            "white" => "White",
            "green" => "Green",
            _ => null,
        };
    }

    /// <summary>True only when two color values are comparable AND
    /// different. Comparable means both are hex (after stripping an
    /// alpha suffix — RRGGBBAA — and '#') or both are names. A name versus a hex
    /// is incomparable — not a contradiction.</summary>
    public static bool ColorsContradict(string wanted, string actual)
    {
        var w = wanted.Trim();
        var a = actual.Trim();
        if (string.Equals(w, a, StringComparison.OrdinalIgnoreCase)) return false;

        var wHex = TryHex(w);
        var aHex = TryHex(a);
        if (wHex is not null && aHex is not null)
            return !string.Equals(wHex, aHex, StringComparison.OrdinalIgnoreCase);
        if (wHex is null && aHex is null)
            return true; // both names, and they differ
        return false; // one name, one hex: incomparable, not a contradiction
    }

    /// <summary>Color comparison that tolerates the two shapes the
    /// dashboard and printers use: a name ("Black") or a hex value
    /// ("000000" / "000000FF" RRGGBBAA). Names compare
    /// case-insensitively; hex values compare on their first 6 digits
    /// (RGB), ignoring an alpha suffix. A name never matches a hex —
    /// that stays unverifiable on the dashboard side, not a pass here.</summary>
    public static bool ColorsMatch(string wanted, string actual)
    {
        var w = wanted.Trim();
        var a = actual.Trim();
        if (string.Equals(w, a, StringComparison.OrdinalIgnoreCase)) return true;

        var wHex = TryHex(w);
        var aHex = TryHex(a);
        if (wHex is not null && aHex is not null)
            return string.Equals(wHex, aHex, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static string? TryHex(string value)
    {
        var v = value.Trim().TrimStart('#');
        if (v.Length == 6 && v.All(Uri.IsHexDigit)) return v.ToUpperInvariant();
        // Bambu tray_color is RRGGBBAA (alpha LAST); the RGB is the
        // first 6 digits. (Was v[2..] on an ARGB assumption, which
        // dropped the red byte and blue-shifted every color.)
        if (v.Length == 8 && v.All(Uri.IsHexDigit)) return v[..6].ToUpperInvariant();
        return null;
    }
}
