// C3D Print Bridge — startup check (2026.1207.1648,
// CONTRACT.md §F.23).
//
// On launch the bridge validates its own setup and reports
// any problem in PLAIN WORDS — in the log and on the tray —
// instead of failing quietly or with a stack trace as the
// only message. Pure logic, harness-tested: config present,
// dashboard URL present and well-formed, API key present,
// printers configured.

namespace C3DBridge;

public static class StartupCheck
{
    /// <summary>Plain-words problems with this setup, in the
    /// order the owner should fix them. Empty = ready.</summary>
    public static IReadOnlyList<string> Validate(BridgeConfig? cfg, string? apiKey)
    {
        var problems = new List<string>();
        if (cfg is null)
        {
            problems.Add("No bridge config file was found — run the installer, or open Configure from the tray to set up the bridge.");
            return problems;
        }
        if (string.IsNullOrWhiteSpace(cfg.DashboardBaseUrl))
            problems.Add("Dashboard address is missing — open Configure from the tray and enter your dashboard URL. It comes from your dashboard download package; it is never guessed.");
        else if (DashboardLink.BuildDashboardUrl(cfg.DashboardBaseUrl) is null)
            problems.Add($"Dashboard address '{cfg.DashboardBaseUrl.Trim()}' is not a valid web address — open Configure and fix it.");
        if (string.IsNullOrWhiteSpace(apiKey))
            problems.Add("Dashboard API key is missing — pair the bridge from your dashboard (pairing code) or paste the key in Configure.");
        if (cfg.Printers.Count == 0)
            problems.Add("No printers are configured — add printers in Configure, or run a network scan from the dashboard to find them.");
        return problems;
    }
}
