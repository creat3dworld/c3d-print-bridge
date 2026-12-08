// GUIDED FIRST-RUN SETUP (Bridge V2b, 2026.1207, CONTRACT.md §F.39).
//
// A tray-guided flow, step by step in plain words:
//   1. Pairing — the dashboard URL comes from the downloaded
//      config (bridge-setup.json next to the exe, `dashboard_url`
//      REQUIRED per the downloader rule — a missing URL stops
//      the flow and says so, instead of guessing a site),
//      plus the pairing code and the machine name.
//   2. Adding printers — via the network scan (Scan Now), so
//      the owner picks from printers the bridge actually heard
//      instead of typing an IP from memory.
//   3. One test print — a small print on the chosen printer
//      that proves the whole path works.
//
// A step that cannot complete says why and stops instead of
// guessing: every step validates its inputs before it runs,
// and the failure reason is plain words the owner can act on
// ("No dashboard URL in bridge-setup.json — download the setup
// file from the dashboard and try again").
//
// This file is the pure flow logic (step order, validation,
// stop reasons) so the harness can test it without a window.
// GuidedSetupForm.cs renders it; the pairing call itself is
// FirstRunProvisioning.RunPairingSetupAsync and the scan is
// NetworkDiscovery.ScanNowAsync.

namespace C3DBridge;

public enum GuidedSetupStep
{
    Pairing = 1,
    Printers = 2,
    TestPrint = 3,
    Done = 4,
}

public sealed record GuidedSetupState(
    GuidedSetupStep Step,
    string DashboardUrl,
    string PairingCode,
    string MachineName,
    int PrintersFound,
    string SelectedPrinter,
    string? Error);

public static class GuidedSetupFlow
{
    public static GuidedSetupState Start() =>
        new(GuidedSetupStep.Pairing, "", "", "", 0, "", null);

    /// <summary>Validate the pairing step's inputs. The
    /// dashboard URL is REQUIRED (downloader rule) and must be
    /// an http(s) URL; the pairing code must be present; the
    /// machine name must slugify to something non-empty.
    /// Returns (ok, error) — error is plain words, never a
    /// code.</summary>
    public static (bool Ok, string? Error) ValidatePairing(string? dashboardUrl, string? code, string? machineName)
    {
        var url = FirstRunProvisioning.NormalizeDashboardUrl(dashboardUrl);
        if (string.IsNullOrWhiteSpace(url))
            return (false, "No dashboard URL in bridge-setup.json — download the setup file from the dashboard and try again.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return (false, $"The dashboard URL '{url}' is not a web address — check bridge-setup.json and try again.");
        if (string.IsNullOrWhiteSpace(code))
            return (false, "No pairing code — copy the code from the dashboard's pairing page and try again.");
        var slug = FirstRunProvisioning.SlugifyMachineName(machineName);
        if (string.IsNullOrWhiteSpace(slug))
            return (false, "No machine name — give this PC a name (letters and numbers) and try again.");
        return (true, null);
    }

    /// <summary>Validate the printers step: the scan must have
    /// found at least one printer, and one must be selected.</summary>
    public static (bool Ok, string? Error) ValidatePrinters(int found, string? selected)
    {
        if (found <= 0)
            return (false, "The scan found no printers — check the printers are on and on the same network, then scan again.");
        if (string.IsNullOrWhiteSpace(selected))
            return (false, "No printer selected — pick one of the printers the scan found.");
        return (true, null);
    }

    /// <summary>Advance one step after its validation passed.
    /// Returns the new state; the error is set (and the step
    /// does NOT advance) when validation fails.</summary>
    public static GuidedSetupState Advance(GuidedSetupState state, string? detail = null)
    {
        return state.Step switch
        {
            GuidedSetupStep.Pairing => ValidatePairing(state.DashboardUrl, state.PairingCode, state.MachineName) switch
            {
                (true, _) => state with { Step = GuidedSetupStep.Printers, Error = null },
                (false, var e) => state with { Error = e },
            },
            GuidedSetupStep.Printers => ValidatePrinters(state.PrintersFound, state.SelectedPrinter) switch
            {
                (true, _) => state with { Step = GuidedSetupStep.TestPrint, Error = null },
                (false, var e) => state with { Error = e },
            },
            GuidedSetupStep.TestPrint => string.IsNullOrWhiteSpace(detail)
                ? state with { Error = "The test print has not finished — wait for it to finish, or cancel the setup." }
                : state with { Step = GuidedSetupStep.Done, Error = null },
            _ => state,
        };
    }

    public static GuidedSetupState Back(GuidedSetupState state) => state.Step switch
    {
        GuidedSetupStep.Printers => state with { Step = GuidedSetupStep.Pairing, Error = null },
        GuidedSetupStep.TestPrint => state with { Step = GuidedSetupStep.Printers, Error = null },
        _ => state,
    };

    public static string StepTitle(GuidedSetupStep step) => step switch
    {
        GuidedSetupStep.Pairing => "1. Connect to your dashboard",
        GuidedSetupStep.Printers => "2. Add your printers",
        GuidedSetupStep.TestPrint => "3. Print a test",
        GuidedSetupStep.Done => "Done",
        _ => "",
    };

    public static string StepHelp(GuidedSetupStep step) => step switch
    {
        GuidedSetupStep.Pairing => "The dashboard address comes from the setup file you downloaded. Paste the pairing code from the dashboard, name this PC, and continue.",
        GuidedSetupStep.Printers => "The bridge listens for printers on your network. Pick the ones you want to use — no IP addresses to type.",
        GuidedSetupStep.TestPrint => "One small print on the printer you picked, to prove the whole path works before real jobs arrive.",
        GuidedSetupStep.Done => "Setup is done. Real jobs can now arrive from the dashboard.",
        _ => "",
    };
}
