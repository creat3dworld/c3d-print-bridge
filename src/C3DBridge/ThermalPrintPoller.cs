// C3D Print Bridge — thermal label print poller
// (THERMAL LABEL PRINTING, 2026.1115.2146, contract §S,
// dashboard 0188; LOCAL PRINTER DETECTION,
// 2026.1115.2147, contract §Q.6).
//
// The dashboard queues print jobs when a shipping label is
// bought with thermal auto-print ON (shipping label + 4x6
// packing sheet), or one test job from the Test Print button
// in Settings. This poller picks them up on the shop PC and
// prints them on the picked label printer (2026.1115.2146:
// FlashLabel Y43BT thermal printer, Windows queue
// "Y43BT Label" on USB001, official FlashLabel driver
// 1.1.3.8; 2026.1115.2147: the printer is no longer
// hardcoded — the dashboard picks it in Settings, or the
// bridge auto-picks the only detected 4x6 printer).
//
// FLOW (one job at a time, in the order served — shipping
// label first, then the packing sheet for the same order):
//  - Poll GET farm/print-jobs?machine_id=… every 30 seconds
//    (same cadence as the slice poller, on the same job-poll
//    tick in the Worker loop).
//  - Claim the job with POST farm/print-report status
//    "started" (first claim wins). A claim that does not
//    reach the dashboard means the job is NOT printed this
//    tick — it stays pending and is re-served on the next
//    poll, so a label is never printed while the dashboard
//    still thinks it is unclaimed.
//  - Download the document PNG over the authenticated
//    print-file route (SHA-256 verified by
//    DownloadFileAsync; a mismatch deletes the file and the
//    job fails — a corrupted file is never printed).
//  - Verify the PNG is really a PNG with a 4x6 (2:3) aspect
//    before printing. A wrong-aspect document is refused,
//    never stretched onto 4x6 paper.
//  - Print on the configured thermal printer at 4x6 ONLY
//    (Marlena, Nov 14, 2026 — standing rule). The paper size
//    comes from the printer's own supported sizes (4x6 in =
//    400x600 hundredths of an inch, name fallback "4x6" /
//    "100x150"). The official FlashLabel driver names its
//    size "100mm x 150mm" and, at 203 dpi, reports it as
//    394x591 — so Find4x6PaperSize also accepts a size
//    within 2% of 400x600 and a name that matches once
//    "mm" is stripped. When the printer offers no 4x6 size
//    the job fails honestly with a reason naming the fix —
//    it is NEVER printed on another size.
//  - Report "done" when the label physically printed (the
//    spooler accepted the job), or "failed" with the reason
//    when it did not — and a failed job ALSO reports
//    thermal_print_failed (source "printer") through the
//    error-report funnel, so the failure surfaces in the
//    dashboard's bridge error alert like any other bridge
//    error (same one-funnel rule as slices, §Q.4).
//
// WHAT THIS POLLER NEVER DOES (BRIDGE = PASS-THROUGH):
// it never decides whether a label should print — it only
// prints jobs the dashboard queued. It never buys a label,
// never touches an order, never renders a PDF, never talks
// to EasyPost. Only labels bought after auto-print was
// turned on are ever queued, and the dashboard enforces
// that; this poller prints what it is given, nothing else.
// A print_job_id reported "done" in this run is never
// printed again in this run, even if the dashboard ever
// re-serves it; a job whose print timed out (outcome
// unknown — the label may still come out) is never
// retried in this run either, so a timeout can never
// double-print. The dashboard's Settings retry is the
// manual path for a failed job.
//
// PRIVACY: a shipping label carries a buyer address. The
// downloaded PNG is a temp file under the bridge temp
// folder and is ALWAYS deleted after the job (best
// effort), like the OCR poller's label files — never left
// on disk, never logged (only the job id, the document
// word and the outcome are logged).

using System.Drawing;
using System.Drawing.Printing;

namespace C3DBridge;

public sealed class ThermalPrintPoller
{
    // How long the printer driver/spooler may take to accept
    // a job before the bridge gives up on it. Print() returns
    // once the job is spooled (fast for a PNG); a longer wait
    // means the spooler is stuck, and blocking the worker loop
    // past this would stall heartbeats and status polls.
    private static readonly TimeSpan PrintTimeout = TimeSpan.FromSeconds(120);

    private readonly DashboardClient _dashboard;
    private readonly BridgeConfig _config;
    private readonly ErrorReporter _errors;
    // Print jobs reported "done" in this run: never printed
    // again in this run, even if the dashboard re-serves one.
    private readonly HashSet<string> _printed = new(StringComparer.OrdinalIgnoreCase);
    // Jobs whose print timed out (outcome unknown — the label
    // may still come out): never retried in this run, so a
    // timeout can never double-print.
    private readonly HashSet<string> _attempted = new(StringComparer.OrdinalIgnoreCase);
    // RETRY LABEL PRINT (2026.1207.1648): first time each
    // job saw its thermal printer unusable, for the 24-hour
    // retry bound. In-memory only, like _attempted/_printed.
    private readonly Dictionary<string, DateTime> _thermalRetryFirstSeen = new(StringComparer.OrdinalIgnoreCase);
    private bool _endpointMissingLogged;
    private bool _noMachineIdLogged;

    public ThermalPrintPoller(DashboardClient dashboard, BridgeConfig config, ErrorReporter errors)
    {
        _dashboard = dashboard;
        _config = config;
        _errors = errors;
    }

    public async Task PollAsync(CancellationToken ct)
    {
        if (!_dashboard.HasKey)
            return;
        if (!_dashboard.HasMachineId)
        {
            // The dashboard serves print jobs only to their
            // assigned machine; a bridge with no machine_id
            // is served nothing. Say so once per run, then
            // stay quiet — this is a config fact, not a
            // per-poll failure.
            if (!_noMachineIdLogged)
            {
                _noMachineIdLogged = true;
                Program.Log("[thermal] No machine_id is configured on this bridge, so the dashboard serves it no print jobs. Set machine_id in bridge-config.json (e.g. \"3d1pc\") for thermal label printing.");
            }
            return;
        }
        var (jobs, problem) = await _dashboard.PollPrintJobsAsync(ct);
        if (jobs is null)
        {
            // 404 = the dashboard thermal routes are not
            // installed yet: log once, then stay quiet until
            // restart, exactly like the OCR missing-route rule.
            if (problem is not null && problem.Contains("not installed", StringComparison.OrdinalIgnoreCase))
            {
                if (!_endpointMissingLogged)
                {
                    _endpointMissingLogged = true;
                    Program.Log($"[thermal] Poll failed: {problem}");
                }
                return;
            }
            if (!string.IsNullOrWhiteSpace(problem))
                Program.Log($"[thermal] Poll failed: {problem}");
            return;
        }
        foreach (var job in jobs)
        {
            if (_printed.Contains(job.PrintJobId) || _attempted.Contains(job.PrintJobId))
                continue; // Never print the same job twice in a run.
            await ProcessJobAsync(job, ct);
        }
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139): a print
    /// failure reports 'failed' to the print-report route AND
    /// an error report (thermal_print_failed, source printer,
    /// with the print_job_id) — one funnel, so no failure
    /// path can report to one channel and forget the other.</summary>
    private async Task ReportPrintFailedAsync(PrintJob job, string reason, CancellationToken ct)
    {
        await _dashboard.ReportPrintAsync(job.PrintJobId, "failed", reason, ct);
        await _errors.ReportAsync("thermal_print_failed", "error", "printer",
            $"Print job {job.PrintJobId} ({job.Document}) failed.", reason, job.PrintJobId, "", ct);
    }

    private async Task ProcessJobAsync(PrintJob job, CancellationToken ct)
    {
        // The job id is the only identifier the dashboard
        // accepts on the report route: without it nothing
        // can be claimed or reported, so refuse it outright.
        if (string.IsNullOrWhiteSpace(job.PrintJobId))
        {
            Program.Log("[thermal] A served print job has no print_job_id; refused, nothing printed.");
            return;
        }
        var document = (job.Document ?? "").Trim().ToLowerInvariant();
        if (document != "shipping_label" && document != "packaging_label" && document != "test")
        {
            Program.Log($"[thermal] Job {job.PrintJobId}: unknown document '{job.Document}'. Failing honestly, nothing printed.");
            await ReportPrintFailedAsync(job, $"Unknown print document '{job.Document}'.", ct);
            return;
        }
        if (!string.Equals((job.DocumentFormat ?? "").Trim(), "png", StringComparison.OrdinalIgnoreCase))
        {
            Program.Log($"[thermal] Job {job.PrintJobId}: document format '{job.DocumentFormat}' is not PNG. Failing honestly, nothing printed.");
            await ReportPrintFailedAsync(job, $"Print document format '{job.DocumentFormat}' is not PNG; the bridge prints PNG only.", ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(job.DocumentUrl))
        {
            Program.Log($"[thermal] Job {job.PrintJobId}: the dashboard served no document URL. Failing honestly, nothing printed.");
            await ReportPrintFailedAsync(job, "The dashboard served no document URL for this print job.", ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(job.DocumentSha256))
        {
            // DownloadFileAsync only verifies the hash when one
            // is supplied — a job with no hash to check against
            // must never print unverified.
            Program.Log($"[thermal] Job {job.PrintJobId}: the dashboard served no SHA-256 for the document. Failing honestly, nothing printed.");
            await ReportPrintFailedAsync(job, "The dashboard served no SHA-256 for this print document, so it cannot be verified before printing.", ct);
            return;
        }
        // LOCAL PRINTER DETECTION (2026.1115.2147,
        // contract §Q.6): the printer for this job is
        // resolved fresh, per job, BEFORE the claim — a
        // dashboard selection wins; with none selected, the
        // only detected 4x6 printer is auto-picked; two or
        // more (or none) fails honestly here, before
        // anything is claimed or downloaded, so the job
        // stays queued for a retry once a printer is picked
        // in Settings. (Reporting "failed" without a prior
        // "started" is the same pattern as the document
        // validation failures above.)
        var (printerName, resolveProblem, autoPicked) = MachineInfo.ResolveThermalPrinterName(_config);
        if (resolveProblem is not null)
        {
            Program.Log($"[thermal] Job {job.PrintJobId}: {resolveProblem}");
            await ReportPrintFailedAsync(job, resolveProblem, ct);
            return;
        }
        // No problem means a name was resolved (selection,
        // auto-pick, or last-resort default); the fallback
        // only narrows the type for the compiler.
        printerName ??= "Y43BT Label";
        if (autoPicked)
            Program.Log($"[thermal] Job {job.PrintJobId}: no printer selected; auto-picked '{printerName}' (the only 4x6 printer on this PC).");
        // RETRY LABEL PRINT (2026.1207.1648): when the label
        // printer is off, the job is NOT claimed and NOT
        // reported failed — it stays 'pending' on the dashboard
        // (the poll serves pending jobs only) and is re-served
        // on the next poll, so it prints when the printer comes
        // back. Bounded: after 24 hours of printer-off, the job
        // is reported failed plainly (naming the bound) instead
        // of retrying forever. A state check that cannot tell
        // ('unknown') never blocks a print — the print is
        // attempted and its own outcome decides.
        var thermalState = ThermalPrinterState.GetState(printerName);
        if (!thermalState.IsUsable && thermalState.Status != "unknown")
        {
            var firstSeen = _thermalRetryFirstSeen.GetValueOrDefault(job.PrintJobId, DateTime.UtcNow);
            _thermalRetryFirstSeen[job.PrintJobId] = firstSeen;
            if (DateTime.UtcNow - firstSeen >= TimeSpan.FromHours(24))
            {
                _thermalRetryFirstSeen.Remove(job.PrintJobId);
                Program.Log($"[thermal] Job {job.PrintJobId}: thermal printer '{printerName}' has been {thermalState.Status} for 24 hours; reporting failed plainly.");
                await ReportPrintFailedAsync(job, $"Thermal printer '{printerName}' has been {thermalState.Status} for 24 hours ({thermalState.Detail}); the label was not printed — turn the printer on and retry from Settings.", ct);
                return;
            }
            Program.Log($"[thermal] Job {job.PrintJobId}: thermal printer '{printerName}' is {thermalState.Status} ({thermalState.Detail}); the job stays queued and will retry when the printer returns.");
            return;
        }
        // Claim first (first claim wins): a claim that does
        // not reach the dashboard means the job stays pending
        // there, so printing now could print a label the
        // dashboard still thinks is unclaimed. Skip this
        // tick; the job is re-served on the next poll.
        var claimed = await _dashboard.ReportPrintAsync(job.PrintJobId, "started", "", ct);
        if (!claimed)
        {
            Program.Log($"[thermal] Job {job.PrintJobId}: the 'started' claim did not reach the dashboard; not printing this tick — the job will be re-served on the next poll.");
            return;
        }
        var pngPath = Path.Combine(Config.TempDir, "print-" + Sanitize(job.PrintJobId) + ".png");
        try
        {
            var (dlOk, dlReason) = await _dashboard.DownloadFileAsync(job.DocumentUrl, pngPath, job.DocumentSha256, ct);
            if (!dlOk)
            {
                Program.Log($"[thermal] Job {job.PrintJobId}: document download failed ({dlReason}).");
                await ReportPrintFailedAsync(job, $"Print document download failed: {dlReason}", ct);
                return;
            }
            byte[] pngBytes;
            try { pngBytes = await File.ReadAllBytesAsync(pngPath, ct); }
            catch (Exception ex)
            {
                Program.Log($"[thermal] Job {job.PrintJobId}: downloaded document could not be read ({ex.Message}).");
                await ReportPrintFailedAsync(job, $"Print document could not be read after download: {ex.Message}", ct);
                return;
            }
            var badPng = ValidatePngDocument(pngBytes);
            if (badPng is not null)
            {
                Program.Log($"[thermal] Job {job.PrintJobId}: document refused ({badPng}).");
                await ReportPrintFailedAsync(job, badPng, ct);
                return;
            }
            var copies = job.Copies >= 1 && job.Copies <= 99 ? job.Copies : 1;
            string? printError;
            var timedOut = false;
            try
            {
                // Print on a worker thread with a timeout so a
                // stuck spooler cannot stall the worker loop
                // (heartbeats and status polls) forever.
                var printTask = Task.Run(() => PrintPng(pngBytes, printerName, copies, job), ct);
                printError = await printTask.WaitAsync(PrintTimeout, ct);
            }
            catch (TimeoutException)
            {
                // Outcome unknown: the background print may
                // still complete and the label may still come
                // out. Never retry it in this run, and say so
                // in the reason — a blind retry here could
                // print the label twice.
                timedOut = true;
                _attempted.Add(job.PrintJobId);
                printError = "The thermal printer did not accept the print job within 120 seconds; the label may still print — check the printer before retrying from Settings.";
                Program.Log($"[thermal] Job {job.PrintJobId}: print timed out after 120 seconds (outcome unknown; not retrying this run).");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                printError = ex.Message;
            }
            if (timedOut || printError is not null)
            {
                if (!timedOut)
                    Program.Log($"[thermal] Job {job.PrintJobId}: print failed ({TrimReason(printError ?? "")}).");
                await ReportPrintFailedAsync(job, TrimReason(printError ?? "Print failed."), ct);
                return;
            }
            _printed.Add(job.PrintJobId);
            _thermalRetryFirstSeen.Remove(job.PrintJobId);
            var done = await _dashboard.ReportPrintAsync(job.PrintJobId, "done", $"Printed {document} on {printerName} (4x6).", ct);
            Program.Log(done
                ? $"[thermal] Job {job.PrintJobId}: printed {document} on {printerName} (4x6) and reported done."
                : $"[thermal] Job {job.PrintJobId}: printed {document} on {printerName} (4x6) but the 'done' report did not reach the dashboard; the job stays 'printing' there and will not be re-served.");
        }
        finally
        {
            // Temp files hold a buyer-addressed label: always
            // removed, best effort, never left on disk.
            try { if (File.Exists(pngPath)) File.Delete(pngPath); } catch { /* best effort */ }
        }
    }

    /// <summary>Validate a downloaded document before it is
    /// printed. Returns null when the bytes are a PNG with a
    /// 4x6 (2:3) aspect, else the failure reason. Pure byte
    /// parsing — no GDI+ — so it runs anywhere, including a
    /// test harness on a PC with no printer. The aspect check
    /// is the 4x6-only rule on the bridge side: the dashboard
    /// guarantees 2:3 on every PNG it queues, so a document
    /// that is not 2:3 is corrupt or from an older build and
    /// must be refused, never stretched onto 4x6 paper. 1%
    /// tolerance covers rounding at odd DPIs.</summary>
    public static string? ValidatePngDocument(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 33)
            return "Print document is too small to be a PNG file.";
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A.
        if (bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47 ||
            bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A)
            return "Print document is not a PNG file.";
        // IHDR must be the first chunk: length at 8, type at
        // 12, width (big-endian) at 16, height at 20.
        if (bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
            return "Print document has no PNG IHDR chunk first; it is not a readable PNG.";
        var width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        if (width <= 0 || height <= 0)
            return "Print document has no usable size.";
        var ratio = (double)width / height;
        if (Math.Abs(ratio - 2.0 / 3.0) > 0.0067)
            return $"Print document is {width}x{height}, not a 4x6 (2:3) document; refused, never printed.";
        return null;
    }

    /// <summary>Print verified PNG bytes on the named Windows
    /// printer at 4x6 only. Returns null on success, else the
    /// failure reason. Runs on a worker thread (see
    /// ProcessJobAsync). The printer must exist (IsValid) and
    /// must offer a 4x6 paper size — when it does not, the job
    /// fails honestly naming the fix instead of printing on
    /// another size. The image is drawn scaled to fill the
    /// full 4x6 page; because the PNG is exactly 2:3, filling
    /// 4x6 paper preserves its aspect exactly (no stretch,
    /// no crop). Print() returns once the job is spooled.</summary>
    private static string? PrintPng(byte[] pngBytes, string printerName, int copies, PrintJob job)
    {
        try
        {
            using var stream = new MemoryStream(pngBytes);
            using var image = Image.FromStream(stream);
            using var doc = new PrintDocument();
            doc.DocumentName = $"C3D {job.Document} {job.PrintJobId}";
            doc.PrinterSettings.PrinterName = printerName;
            if (!doc.PrinterSettings.IsValid)
                return $"Thermal printer '{printerName}' was not found on this PC. Check the printer is connected and the printer picked in Settings (or thermal_printer_name in bridge-config.json).";
            var paper = ThermalPaper.Find4x6PaperSize(doc.PrinterSettings);
            if (paper is null)
                return $"Thermal printer '{printerName}' does not offer a 4x6 paper size. Set the printer preference paper size to 4x6 in Windows (printer properties) and retry — the bridge never prints any other size.";
            doc.DefaultPageSettings.PaperSize = paper;
            doc.DefaultPageSettings.Landscape = false;
            doc.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
            doc.OriginAtMargins = false;
            doc.PrinterSettings.Copies = (short)copies;
            // Graphics is annotated nullable: a null surface
            // must fail the job honestly, never read as a
            // successful print.
            var pageFailed = false;
            doc.PrintPage += (_, e) =>
            {
                var g = e.Graphics;
                if (g is null)
                {
                    pageFailed = true;
                    e.HasMorePages = false;
                    e.Cancel = true;
                    return;
                }
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, e.PageBounds);
                e.HasMorePages = false;
            };
            doc.Print();
            if (pageFailed)
                return "The printer gave no drawing surface for the page; nothing printed.";
            return null;
        }
        catch (Exception ex)
        {
            return TrimReason(ex.Message);
        }
    }

    private static string TrimReason(string s)
    {
        s = (s ?? "").Trim();
        return s.Length <= 200 ? s : s[..200] + "…";
    }

    private static string Sanitize(string name)
    {
        // FARM REWRITE (2026.1117.2136, B5): invalid filename
        // characters become hyphens, never underscores, and
        // underscores already in the name are hyphenated too.
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '-');
        name = FileNames.Hyphenate(name);
        return string.IsNullOrWhiteSpace(name) ? "print-job" : name;
    }
}
