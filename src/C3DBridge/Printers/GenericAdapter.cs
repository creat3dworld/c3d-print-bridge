// C3D Print Bridge — generic adapter for brands outside Bambu/Snapmaker.
//
// A generic printer's config is saved and shown in the dashboard,
// but live status polling is not supported yet for unknown
// firmwares — the bridge never fakes a status. It reports
// offline with a clear reason, and upload/start are refused
// honestly instead of guessing a protocol.
using C3DBridge;

namespace C3DBridge.Printers;

public sealed class GenericAdapter : IPrinterAdapter
{
    private readonly PrinterConfig _cfg;
    public GenericAdapter(PrinterConfig cfg) { _cfg = cfg; Name = cfg.Name; Type = cfg.Type; Ip = cfg.Ip; }
    public string Name { get; }
    public string Type { get; }
    public string Ip { get; }
    /// <summary>IP AUTO-FIX (2026.1130.1780, §F.17): no live
    /// adapter yet, so no live address is ever proven — null.</summary>
    public string? LiveIp => null;
    // AUTO BED CHECK (2026.1118.2137, B2): reason the last
    // snapshot attempt returned null (SnapshotRules code), or
    // null when the last attempt succeeded. Set on EVERY null
    // return from TryGetSnapshotAsync.
    private string? _lastSnapshotError;
    /// <summary>Reason the last snapshot attempt returned null
    /// (SnapshotRules code); null when the last attempt
    /// succeeded or none has been attempted.</summary>
    public string? LastSnapshotError => _lastSnapshotError;
    /// <summary>True when an owner-set snapshot URL is known
    /// for this printer (generic brands have no discovery).</summary>
    public bool HasKnownSnapshotUrl => !string.IsNullOrWhiteSpace(_cfg.SnapshotUrl);
    // 2026.1030.1511-farm-dedupe: generic identity is the configured serial.
    public string SerialKey => _cfg.Serial ?? "";
    public Task<PrinterStatus> GetStatusAsync(CancellationToken ct)
        => Task.FromResult(new PrinterStatus { Name = Name, Type = Type, Ip = Ip, Serial = SerialKey, State = "offline", Detail = $"Generic brand '{_cfg.Type}' — no live adapter yet, config saved." });
    public Task<(bool Ok, string Reason)> UploadFileAsync(string localPath, string fileName, CancellationToken ct)
        => Task.FromResult((false, $"Generic brand '{_cfg.Type}' — upload not supported yet."));
    public Task<(bool Ok, string Reason)> StartPrintAsync(string fileName, string jobKey, CancellationToken ct, string? localPath = null, int? trayIndex = null, int?[]? trayMap = null, string? buildPlateType = null)
        => Task.FromResult((false, $"Generic brand '{_cfg.Type}' — start not supported yet."));
    /// <summary>WAKE (2026.1126.1768-wake-stale-recovery):
    /// no live adapter yet, so no live report clock, no light
    /// to turn on, no bed to jog, and no latch to clear.</summary>
    public DateTime LastLiveReportUtc => DateTime.MinValue;
    /// <summary>TARGETED RECOVERY (Bridge V2a, 2026.1207,
    /// CONTRACT.md §F.36): generic brands have no live
    /// connection to restart — reports "not supported",
    /// never pretends.</summary>
    public Task<(bool Ok, string Reason)> RecoverConnectionAsync(CancellationToken ct)
        => Task.FromResult((false, $"Generic brand '{_cfg.Type}' — no live connection to restart."));

    public Task<(bool Ok, string Reason)> WakeLightAsync(CancellationToken ct)
        => Task.FromResult((false, $"Generic brand '{_cfg.Type}' — wake light not supported yet."));
    public Task<(bool Ok, string Reason)> JogBedAsync(CancellationToken ct)
        => Task.FromResult((false, $"Generic brand '{_cfg.Type}' — bed jog not supported yet."));
    public Task<(bool Ok, string Reason)> ClearLatchedErrorAsync(CancellationToken ct)
        => Task.FromResult((false, $"Generic brand '{_cfg.Type}' — latch clear not supported yet."));
    public string SnapshotSource => "owner_snapshot_url";
    // Feed (2276): no feed discovery for generic brands —
    // no brand-local camera endpoint is defined for them.
    public string FeedType => "none";
    public string? FeedUrl => null;
    public Task<string?> TryAutoDiscoverFeedAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>No auto-discovery for generic brands (2275):
    /// no brand-local camera endpoint is defined for them, so
    /// discovery always returns null and an owner-set URL is
    /// never overwritten or replaced.</summary>
    public Task<string?> TryAutoDiscoverSnapshotUrlAsync(CancellationToken ct)
        => Task.FromResult<string?>(null);

    public async Task<byte[]?> TryGetSnapshotAsync(CancellationToken ct)
    {
        // Same rule as every other adapter: a snapshot only
        // when the owner set a snapshot URL. No URL = no image,
        // never a guessed URL and never a placeholder.
        // AUTO BED CHECK (2026.1118.2137, B2): every null return
        // sets LastSnapshotError so the Worker can report why.
        if (string.IsNullOrWhiteSpace(_cfg.SnapshotUrl))
        {
            _lastSnapshotError = SnapshotRules.NoSnapshotSource;
            return null;
        }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var bytes = await http.GetByteArrayAsync(_cfg.SnapshotUrl, ct);
            if (bytes.Length < 100 || bytes.Length > 2_000_000)
            {
                _lastSnapshotError = SnapshotRules.NonJpegOrBadSize;
                return null;
            }
            if (bytes[0] != 0xFF || bytes[1] != 0xD8)
            {
                _lastSnapshotError = SnapshotRules.NonJpegOrBadSize;
                return null;
            }
            _lastSnapshotError = null;
            return bytes;
        }
        catch
        {
            _lastSnapshotError = SnapshotRules.HttpUnreachable;
            return null;
        }
    }
}
