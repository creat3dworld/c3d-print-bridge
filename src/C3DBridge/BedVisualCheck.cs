// 2026.1211.1715-visual-bed-failure-ai — automatic visual
// bed-clear (Marlena Dec 11, 2026: "It should never ask if
// the bed is clear, it should visually check. Make this
// automatic"). Own implementation; no third-party code or
// model weights copied (reference projects checked Dec 11:
// Obico / Bambuddy are AGPL-3.0 — concepts only).
//
// The bridge captures the printer camera snapshot (P2S/X2D
// Bambu, U1 Snapmaker — same TryGetSnapshotAsync path as
// bed view) and asks the LOCAL Ollama vision model on this
// PC (localhost only, never cloud) for a strict JSON
// verdict. Clear auto-clears ONLY at high confidence on
// two consecutive frames; object / uncertain / no model /
// no snapshot holds, with the snapshot pushed to the
// dashboard as evidence. Never asks the user.
using System.Text.Json;

namespace C3DBridge;

public sealed record BedVisualVerdict(string State, int Confidence, string Reason, string Model)
{
    public bool IsClear => State == "clear" && Confidence >= BedVisualCheck.ClearConfidenceMin;
    public bool IsObject => State == "object";
}

public static class BedVisualCheck
{
    public const int ClearConfidenceMin = 85;
    public const string Source = "visual_ai";
    /// <summary>Vision model auto-pulled when none installed.</summary>
    public const string DefaultVisionModel = "qwen2.5vl:7b";

    public const string Prompt =
        "You are checking a 3D printer camera photo before a print starts. " +
        "Look only at the flat build plate / print bed surface. " +
        "Reply with ONLY JSON: {\"state\":\"clear|object|uncertain\",\"confidence\":0-100,\"reason\":\"short\"}. " +
        "clear = the plate is visibly empty: no printed part, no partial print, no loose filament, no tools or debris on the plate. " +
        "object = anything sits on the plate. uncertain = plate not clearly visible, too dark, blocked by the toolhead, or you cannot tell. " +
        "When in doubt choose uncertain, never clear.";

    /// <summary>Pick an installed vision-capable model, or null.</summary>
    public static string? PickVisionModel(IReadOnlyList<string> models)
    {
        string[] hints = { "qwen2.5vl", "qwen2-vl", "qwen3-vl", "llava", "llama3.2-vision", "moondream", "minicpm-v", "bakllava", "vision" };
        foreach (var h in hints)
            foreach (var m in models)
                if (m.Contains(h, StringComparison.OrdinalIgnoreCase)) return m;
        return null;
    }

    /// <summary>Parse the model reply. Anything unreadable is
    /// uncertain — never clear.</summary>
    public static BedVisualVerdict Parse(string? reply, string model)
    {
        try
        {
            var text = (reply ?? "").Trim();
            var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
            if (start < 0 || end <= start) return Uncertain("vision reply unreadable", model);
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var r = doc.RootElement;
            var state = r.TryGetProperty("state", out var s) ? (s.GetString() ?? "").Trim().ToLowerInvariant() : "";
            var conf = r.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? (int)Math.Round(c.GetDouble()) : 0;
            var reason = r.TryGetProperty("reason", out var why) ? (why.GetString() ?? "") : "";
            if (state is not ("clear" or "object" or "uncertain")) return Uncertain("vision state unknown: " + state, model);
            conf = Math.Clamp(conf, 0, 100);
            if (state == "clear" && conf < ClearConfidenceMin)
                return new BedVisualVerdict("uncertain", conf, "clear below confidence bar: " + reason, model);
            return new BedVisualVerdict(state, conf, reason, model);
        }
        catch { return Uncertain("vision reply unreadable", model); }
    }

    public static BedVisualVerdict Uncertain(string reason, string model = "") =>
        new("uncertain", 0, reason, model);

    /// <summary>Two-frame rule: clear needs BOTH frames clear;
    /// any object frame holds as object; else uncertain.</summary>
    public static BedVisualVerdict Combine(BedVisualVerdict a, BedVisualVerdict b)
    {
        // 2026.1213.0358: object needs BOTH frames (was any).
        if (a.IsObject && b.IsObject)
            return new BedVisualVerdict("object", Math.Min(a.Confidence, b.Confidence),
                "two camera frames object: " + b.Reason, b.Model);
        if (a.IsClear && b.IsClear)
            return new BedVisualVerdict("clear", Math.Min(a.Confidence, b.Confidence),
                "two camera frames clear: " + b.Reason, b.Model);
        return Uncertain("frames disagree or low confidence (" + a.State + "/" + b.State + ")", b.Model);
    }
}
