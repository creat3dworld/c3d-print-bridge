// C3D Print Bridge — dashboard HTTP client.
//
// OUTBOUND ONLY. The dashboard lives on a remote web host and the
// bridge lives on the home LAN behind NAT, so the dashboard can
// never connect to the bridge. Every contact is initiated here:
// heartbeat, status pushes, job polls, progress reports, snapshot
// uploads. This client never opens a listening socket.
//
// AUTH: every request carries the per-bridge API key in an
// Authorization: Bearer header. The key is generated on the
// dashboard settings page (shown once) and stored ONLY in the
// restricted local key file on the PC. A 401 means the key is
// missing, revoked, or rotated — the bridge stops polling jobs,
// logs a plain-language warning, and keeps sending heartbeats at a
// slow rate so the dashboard can show the problem. It never
// retries a rejected key aggressively, and never falls back to
// unauthenticated requests.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace C3DBridge;

public sealed class DashboardClient : IDisposable
{
    private readonly HttpClient _http;
    /// <summary>SLICE REPORT TIMEOUT (2026.1116.1538):
    /// a second client for large uploads only. The shared
    /// client times out at 30 s, but a slice report carries
    /// a whole G-code file base64-encoded (~75 MB for the
    /// Christmas Tree Dragon) — upload + WordPress parsing
    /// + base64-decoding + saving cannot finish in 30 s, so
    /// every large report timed out identically and the
    /// bridge re-sliced from scratch in a loop. This client
    /// allows 10 minutes; only ReportSliceAsync uses it.
    /// Every other request keeps the 30 s client.</summary>
    private readonly HttpClient _httpLarge;
    private readonly string _baseUrl;
    private readonly string _bridgeName;
    private string? _apiKey;
    private bool _keyRejected;
    // MULTI-BRIDGE (2026.1108, slice priority queue): this
    // bridge's slice-machine identity, from bridge-config.json
    // (machine_id / machine_name). Null = legacy mode: no
    // machine_id is sent on any request and the slice_machine
    // block is omitted, so the bridge behaves exactly as the
    // single-bridge bridge did before. _config is kept only
    // for the slicer-presence check in the heartbeat block.
    private readonly string? _machineId;
    private readonly string? _machineName;
    // BRIDGE-CONFIG HEALTH (2026.1109.2139): the config
    // this client reports the slice_machine block from.
    // UpdateConfig replaces it when a fetched machine
    // config or SlicerSetup changes the local config, so
    // the heartbeat block reflects the new slicer paths
    // without a restart.
    private BridgeConfig? _config;
    /// <summary>Highest machine_config_version seen in a
    /// heartbeat/status response body so far (0 = none
    /// seen yet). The Worker re-fetches the machine
    /// config when this passes the version it last
    /// applied (CONTRACT.md §Q.1).</summary>
    public int MachineConfigVersionSeen { get; private set; }

    /// <summary>OFFLINE-FIRST QUEUE (Bridge V2a, 2026.1207,
    /// CONTRACT.md §F.27): the persisted queue + outbox,
    /// set by the Worker after construction (same pattern
    /// as FarmPoller.NetworkDiscovery). Null means no
    /// outbox on this bridge — a failed report is then
    /// simply lost, exactly as before this build.</summary>
    public OfflineQueue? Outbox { get; set; }

    /// <summary>OFFLINE-FIRST QUEUE (V2a): queue one
    /// undelivered result when the dashboard never saw it
    /// (transport failure, status 0) or may have failed
    /// to store it (5xx). A 4xx is a refusal — re-sending
    /// cannot help — so it is never queued. Only
    /// job/control/alert reports enter the outbox:
    /// heartbeats and status pushes are live-only and
    /// re-sending a stale one would lie.</summary>
    /// <returns>True when the report was actually queued
    /// in the outbox (it will be re-sent); false when it
    /// was NOT (no outbox, a 4xx refusal, or an
    /// unserializable payload) — that report is lost
    /// unless the caller retries it itself. PAUSE AUDIT
    /// (2026.1212.1649-pause-audit-fixes): the pause
    /// episode gate releases on a non-outboxed failure so
    /// the paused report is retried, never silently lost
    /// behind a standing claim.</returns>
    private bool MaybeOutbox(string endpoint, object payload, HttpStatusCode status)
    {
        if (Outbox is null) return false;
        var code = (int)status;
        if (code != 0 && code < 500) return false;
        try
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            Outbox.EnqueueOutbox(endpoint, json, DateTime.UtcNow);
            return true;
        }
        catch { /* an unserializable payload is dropped, never a crash */ return false; }
    }

    /// <summary>OFFLINE-FIRST QUEUE (V2a): POST one
    /// outbox entry verbatim (the stored JSON body, not
    /// re-serialized from an object — the dashboard
    /// dedupes by job id + status exactly as it does a
    /// live report).</summary>
    public async Task<(bool Ok, HttpStatusCode Status)> PostRawAsync(string endpoint, string payloadJson, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var (ok, status, _) = await SendAsync(HttpMethod.Post, endpoint, doc.RootElement, ct);
            return (ok, status);
        }
        catch (Exception ex)
        {
            Program.Log($"[offline-queue] Outbox entry for {endpoint} could not be re-sent ({ex.Message}); dropping it.");
            return (false, HttpStatusCode.BadRequest);
        }
    }

    /// <summary>OFFLINE-FIRST QUEUE (V2a): flush the
    /// outbox oldest-first. A 2xx drops the entry; a 4xx
    /// refusal drops it too (retrying cannot help); a
    /// transport failure stops the flush (the rest stays
    /// queued for the next flush); an entry that fails 10
    /// times is dropped as exhausted. Returns how many
    /// entries were delivered.</summary>
    public async Task<int> FlushOutboxAsync(CancellationToken ct)
    {
        if (Outbox is null) return 0;
        var flushed = 0;
        while (Outbox.PeekOutbox() is { } entry)
        {
            var (ok, status) = await PostRawAsync(entry.Endpoint, entry.PayloadJson, ct);
            if (ok)
            {
                Outbox.DropHeadDelivered(DateTime.UtcNow);
                flushed++;
                continue;
            }
            var code = (int)status;
            if (code != 0 && code < 500)
            {
                Outbox.DropHeadRefused(DateTime.UtcNow);
                Program.Log($"[offline-queue] Outbox entry for {entry.Endpoint} was refused by the dashboard ({code}); dropping it.");
                continue;
            }
            if (Outbox.NoteHeadTransportFailure(DateTime.UtcNow))
                Program.Log($"[offline-queue] Outbox entry for {entry.Endpoint} failed {OfflineQueue.MaxOutboxAttempts} times; dropping it as exhausted.");
            break; // transport failure: stop, keep the rest queued
        }
        if (flushed > 0)
            Program.Log($"[offline-queue] Flushed {flushed} queued result(s) to the dashboard.");
        return flushed;
    }

    /// <summary>SCRIPT VERSIONS (2026.1116.0211, contract
    /// §T.3): highest scripts_version seen in a
    /// heartbeat/status/machine-config/scripts response
    /// body so far (0 = none seen yet — an older
    /// dashboard serves no scripts version). The Worker
    /// syncs the helper scripts when this passes the
    /// version last applied; the before-print gate reads
    /// it fresh at job start.</summary>
    public int ScriptsVersionSeen { get; private set; }

    /// <summary>UPDATE-NOTIFY (2026.1206.1805, contract
    /// §Q.5): the latest bridge version the dashboard
    /// knows (from its GitHub refresh / fleet learning),
    /// read out of every heartbeat/status response body —
    /// same pattern as ReadMachineConfigVersion (a missing
    /// or unreadable value is not a version — ignore it
    /// silently). "" = the dashboard has not advertised
    /// one. The dashboard's latest is monotonic by
    /// construction (its option only ever moves forward),
    /// so the last advertised value is kept verbatim.</summary>
    public string DashboardLatestBridgeVersion { get; private set; } = "";

    /// <summary>UPDATE-NOTIFY (2026.1206.1805): whether the
    /// dashboard says the advertised latest version is
    /// strictly newer than the version this bridge reported
    /// in the same request. Read out of every
    /// heartbeat/status response body; false when absent.
    /// A hint only — the notifier compares the version
    /// itself and verifies against GitHub before acting.</summary>
    public bool DashboardUpdateAvailable { get; private set; }

    /// <summary>2026.1211.1540-bridge-updates-dashboard:
    /// the dashboard's per-bridge auto-update toggle from
    /// the heartbeat/status response (bridge_auto_update).
    /// Null = the dashboard did not serve one, so the local
    /// config toggle stands; when present it OVERRIDES the
    /// local toggle.</summary>
    public bool? DashboardAutoUpdate { get; private set; }

    /// <summary>2026.1211.1540: the dashboard's update
    /// command from the heartbeat/status response
    /// (bridge_update_command, e.g. "update_now") plus its
    /// command id when served. Null = no command. The
    /// notifier dedupes by command id so a command the
    /// dashboard keeps serving fires once.</summary>
    public string? BridgeUpdateCommand { get; private set; }
    public string? BridgeUpdateCommandId { get; private set; }
    /// <summary>2026.1211.1540: the queued command's
    /// target_version + channel (§Y command shape {id,
    /// action, target_version, channel, queued_at}). The
    /// channel overrides the config channel for the check
    /// the command triggers.</summary>
    public string? BridgeUpdateCommandTargetVersion { get; private set; }
    public string? BridgeUpdateCommandChannel { get; private set; }

    /// <summary>DEV RUN SCRIPT (2026.1212.2045-dev-run-script,
    /// contract §Z.6): developer mode as the dashboard last
    /// REPORTED it (developer_mode on a heartbeat/status
    /// response, the agent-commands envelope, or the dev-scripts
    /// envelope). Null = never reported — and null is NOT on:
    /// DevRunScriptPoller does not even poll for queued scripts
    /// until this is true and recent
    /// (DevRunScript.DeveloperModeMaxAge). An explicit false
    /// report turns polling off at once. A response that does
    /// not carry the field changes nothing (an older dashboard
    /// must not silently flip the gate either way).</summary>
    public bool? DeveloperModeReported { get; private set; }
    public DateTime DeveloperModeReportedUtc { get; private set; } = DateTime.MinValue;

    /// <summary>Record a developer_mode report. Transitions are
    /// logged once so the log shows exactly when queued-script
    /// polling armed/disarmed; a repeated same-value report only
    /// refreshes the timestamp.</summary>
    public void NoteDeveloperMode(bool enabled, string source)
    {
        var changed = DeveloperModeReported != enabled;
        DeveloperModeReported = enabled;
        DeveloperModeReportedUtc = DateTime.UtcNow;
        if (changed)
            Program.Log(enabled
                ? $"[dev-script] Developer mode reported ON by the dashboard ({source}); queued-script polling enabled."
                : $"[dev-script] Developer mode reported OFF by the dashboard ({source}); queued-script polling disabled.");
    }

    /// <summary>SCRIPT VERSIONS (2026.1116.0211, contract
    /// §T.3): the scripts version this bridge has
    /// applied, supplied by the Worker (it owns the
    /// BridgeScriptsSync that tracks it). The heartbeat
    /// slice_machine block reports it so the dashboard
    /// can show Current / Behind per machine. Null =
    /// not wired up; the block then reports 0.</summary>
    public Func<int>? ScriptsVersionProvider { get; set; }

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790-install-
    /// slicers, dashboard 0326): this bridge's approval
    /// status as the dashboard last reported it —
    /// "approved" / "pending" / "revoked". Defaults to
    /// "approved": an older dashboard serves no status
    /// at all, and on it the bridge is effectively
    /// approved (there is no authorization list to be
    /// pending on). Updated from every heartbeat/status
    /// success body (ReadAuthorizationStatus) and from
    /// every authorization-gate error body (SendAsync).
    /// The tray reads it for its status line; the sync
    /// classes read IsAuthorizationGated before fetching
    /// anything the dashboard only serves to approved
    /// bridges.</summary>
    public string AuthorizationStatus { get; private set; } = "approved";

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790):
    /// the dashboard's plain-language message for the
    /// current authorization status (its own wording,
    /// e.g. "This bridge is waiting for approval..."),
    /// or null when approved / never served. Never a key,
    /// never a code value — safe to log and to show.</summary>
    public string? AuthorizationMessage { get; private set; }

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): true
    /// while the dashboard has this bridge pending or
    /// revoked. Polls normalize to "no work, no problem"
    /// while gated; the gated fetches name the gate
    /// instead of a generic failure; the sync classes
    /// skip their fetch entirely while gated.</summary>
    public bool IsAuthorizationGated =>
        string.Equals(AuthorizationStatus, "pending", StringComparison.OrdinalIgnoreCase)
        || string.Equals(AuthorizationStatus, "revoked", StringComparison.OrdinalIgnoreCase);

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): read
    /// the authorization gate out of an error body — the
    /// WP_Error shape {"code": "...", "message": "..."}.
    /// Returns "pending" for a 403
    /// c3d_bridge_pending_approval, "revoked" for a 401
    /// c3d_bridge_revoked, else null. A plain 401 (bad
    /// key, no revoked code) is NOT a gate — the key is
    /// genuinely rejected and KeyRejected still applies.</summary>
    internal static string? ParseAuthorizationGate(HttpStatusCode status, string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("code", out var codeEl)
                || codeEl.ValueKind != JsonValueKind.String)
                return null;
            var code = codeEl.GetString() ?? "";
            if (status == HttpStatusCode.Forbidden
                && string.Equals(code, "c3d_bridge_pending_approval", StringComparison.Ordinal))
                return "pending";
            if (status == HttpStatusCode.Unauthorized
                && string.Equals(code, "c3d_bridge_revoked", StringComparison.Ordinal))
                return "revoked";
            return null;
        }
        catch { return null; }
    }

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): the
    /// plain-language problem for a gated fetch — the
    /// dashboard's own message when one was served, else
    /// the bridge's wording. Names the status, never a
    /// generic "fetch failed".</summary>
    internal string AuthorizationGateProblem(string gate) =>
        !string.IsNullOrWhiteSpace(AuthorizationMessage) ? AuthorizationMessage!.Trim()
        : gate == "revoked"
            ? "This bridge has been revoked on the dashboard. Approve it again under Authorized Bridges before it can work."
            : "This bridge is waiting for approval on the dashboard. Approve it under Authorized Bridges (Overview > Install bridge client) before it can work.";

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): record
    /// a new authorization status (from a gate error or a
    /// success body). A change is logged once, with the
    /// dashboard's message when one was served — so a
    /// pending bridge says so in the log instead of
    /// failing polls silently, and an approval is visible
    /// the moment it lands. A repeated same-status report
    /// costs no log line.</summary>
    private void SetAuthorizationStatus(string status, string? message)
    {
        var norm = (status ?? "").Trim().ToLowerInvariant();
        if (norm is not ("approved" or "pending" or "revoked")) return;
        if (!string.IsNullOrWhiteSpace(message)) AuthorizationMessage = message.Trim();
        if (string.Equals(norm, AuthorizationStatus, StringComparison.OrdinalIgnoreCase)) return;
        AuthorizationStatus = norm;
        Program.Log(norm == "approved"
            ? "Bridge authorization: approved on the dashboard — polling resumes normally."
            : $"Bridge authorization: {norm} on the dashboard. " +
              (AuthorizationMessage ?? (norm == "revoked"
                  ? "Approve it again under Authorized Bridges before it can work."
                  : "Approve it under Authorized Bridges (Overview > Install bridge client) before it can work.")));
    }

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): log a
    /// gated-fetch skip once per authorization status
    /// value. The sync classes call this instead of
    /// fetching while gated (the dashboard serves nothing
    /// to a pending/revoked bridge), so a 2-minute
    /// recheck cadence costs no repeated log line. The
    /// caller keeps its own last-logged field; a status
    /// change logs again, so an approval is visible the
    /// moment it lands.</summary>
    internal void LogAuthorizationGateSkipOnce(ref string? lastLogged, string area)
    {
        var status = AuthorizationStatus;
        if (string.Equals(status, lastLogged, StringComparison.OrdinalIgnoreCase)) return;
        lastLogged = status;
        Program.Log($"[{area}] Not fetched: this bridge is {status} on the dashboard — approve it under Authorized Bridges (Overview > Install bridge client) before it can work.");
    }

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): read
    /// authorization_status (+ authorization_message) out
    /// of a heartbeat/status success body — same pattern
    /// as ReadMachineConfigVersion (a missing or
    /// unreadable value is not a status — ignore it
    /// silently, so older dashboards keep the "approved"
    /// default). Only ever called with a successful
    /// response body.</summary>
    private void ReadAuthorizationStatus(string body)
    {
        if (string.IsNullOrEmpty(body)) return;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("authorization_status", out var el)
                || el.ValueKind != JsonValueKind.String)
                return;
            var status = el.GetString() ?? "";
            string? message = null;
            if (doc.RootElement.TryGetProperty("authorization_message", out var m)
                && m.ValueKind == JsonValueKind.String)
                message = m.GetString();
            SetAuthorizationStatus(status, message);
        }
        catch { return; }
    }

    private string? _lastFarmPayloadSig;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public bool KeyRejected => _keyRejected;
    public bool HasKey => !string.IsNullOrEmpty(_apiKey);

    /// <summary>2026.1207.1648 (§Y): the configured dashboard
    /// base URL + API key, for the update notifier's
    /// dashboard-first check. In-process only; the key is
    /// never logged.</summary>
    public string DashboardBaseUrl => _baseUrl;
    public string? ApiKey => _apiKey;
    /// <summary>Normalized machine_id, or null in legacy mode.</summary>
    public string? MachineId => _machineId;
    public bool HasMachineId => _machineId is not null;

    public DashboardClient(string baseUrl, string bridgeName, string? apiKey, BridgeConfig? config = null)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _bridgeName = bridgeName;
        _apiKey = apiKey;
        _config = config;
        if (config is not null)
        {
            var (id, problem) = MachineInfo.NormalizeMachineId(config.MachineId);
            _machineId = id;
            _machineName = string.IsNullOrWhiteSpace(config.MachineName) ? null : config.MachineName!.Trim();
            if (problem is not null)
                Program.Log($"WARNING: {problem}; running in legacy mode (no machine_id sent, all unassigned slice jobs claimed as before).");
        }
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("C3DBridge/1.0");
        _httpLarge = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _httpLarge.DefaultRequestHeaders.UserAgent.ParseAdd("C3DBridge/1.0");
    }

    public void UpdateKey(string? apiKey)
    {
        _apiKey = apiKey;
        _keyRejected = false;
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// replace the config the slice_machine heartbeat block
    /// is built from (after a machine-config fetch or a
    /// SlicerSetup discovery changed the local config on
    /// disk). The caller owns the save; this only swaps
    /// the in-memory reference.</summary>
    public void UpdateConfig(BridgeConfig config)
    {
        _config = config;
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// read machine_config_version out of a heartbeat/status
    /// response body, following the AdoptRotatedKey pattern
    /// (a missing or unreadable value is not a version —
    /// ignore it silently). Only ever moves forward.</summary>
    private void ReadMachineConfigVersion(string body)
    {
        if (string.IsNullOrEmpty(body)) return;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("machine_config_version", out var el) || el.ValueKind != JsonValueKind.Number) return;
            if (!el.TryGetInt32(out var version) || version <= 0) return;
            if (version > MachineConfigVersionSeen) MachineConfigVersionSeen = version;
        }
        catch { return; }
    }

    /// <summary>SCRIPT VERSIONS (2026.1116.0211, contract
    /// §T.3): read scripts_version out of a
    /// heartbeat/status/machine-config/scripts response
    /// body — same pattern as ReadMachineConfigVersion
    /// (a missing or unreadable value is not a version).
    /// Only ever moves forward.</summary>
    private void ReadScriptsVersion(string body)
    {
        if (string.IsNullOrEmpty(body)) return;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("scripts_version", out var el) || el.ValueKind != JsonValueKind.Number) return;
            if (!el.TryGetInt32(out var version) || version <= 0) return;
            if (version > ScriptsVersionSeen) ScriptsVersionSeen = version;
        }
        catch { return; }
    }

    /// <summary>UPDATE-NOTIFY (2026.1206.1805, contract
    /// §Q.5): read bridge_version_latest +
    /// bridge_update_available out of a heartbeat/status
    /// response body — same pattern as
    /// ReadMachineConfigVersion (a missing or unreadable
    /// value is not a version / not a flag — ignore it
    /// silently). Called on every successful heartbeat
    /// and status push, so the bridge learns of a pushed
    /// update on its next poll at the latest, without a
    /// restart or a manual Get updates click.</summary>
    private void ReadBridgeUpdateInfo(string body)
    {
        if (string.IsNullOrEmpty(body)) return;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("bridge_version_latest", out var latestEl) && latestEl.ValueKind == JsonValueKind.String)
            {
                var latest = (latestEl.GetString() ?? "").Trim();
                if (!string.IsNullOrEmpty(latest))
                    DashboardLatestBridgeVersion = latest;
            }
            if (doc.RootElement.TryGetProperty("bridge_update_available", out var availEl)
                && (availEl.ValueKind == JsonValueKind.True || availEl.ValueKind == JsonValueKind.False))
                DashboardUpdateAvailable = availEl.GetBoolean();
            // 2026.1211.1540: dashboard update controls on
            // the same response — bridge_auto_update (bool,
            // overrides the local toggle when present) and
            // bridge_update_command ("update_now", as a plain
            // string or an object carrying command + id; a
            // sibling bridge_update_command_id is also read).
            // Absent/wrong-typed fields leave the last values
            // alone, same as the fields above; an explicit
            // null/empty command clears a served command.
            if (doc.RootElement.TryGetProperty("bridge_auto_update", out var autoEl)
                && (autoEl.ValueKind == JsonValueKind.True || autoEl.ValueKind == JsonValueKind.False))
                DashboardAutoUpdate = autoEl.GetBoolean();
            if (doc.RootElement.TryGetProperty("bridge_update_command", out var cmdEl))
            {
                if (cmdEl.ValueKind == JsonValueKind.Null)
                {
                    BridgeUpdateCommand = null;
                    BridgeUpdateCommandId = null;
                    BridgeUpdateCommandTargetVersion = null;
                    BridgeUpdateCommandChannel = null;
                }
                else
                {
                    var (command, commandId, targetVersion, commandChannel) = Updater.ParseUpdateCommand(cmdEl);
                    if (command is not null)
                    {
                        BridgeUpdateCommand = command;
                        BridgeUpdateCommandId = commandId;
                        BridgeUpdateCommandTargetVersion = targetVersion;
                        BridgeUpdateCommandChannel = commandChannel;
                    }
                    else if (cmdEl.ValueKind == JsonValueKind.String)
                    {
                        // An explicitly empty string clears.
                        BridgeUpdateCommand = null;
                        BridgeUpdateCommandId = null;
                        BridgeUpdateCommandTargetVersion = null;
                        BridgeUpdateCommandChannel = null;
                    }
                }
            }
            if (doc.RootElement.TryGetProperty("bridge_update_command_id", out var cmdIdEl))
            {
                if (cmdIdEl.ValueKind == JsonValueKind.String)
                    BridgeUpdateCommandId = Updater.NullIfBlank(cmdIdEl.GetString());
                else if (cmdIdEl.ValueKind == JsonValueKind.Number)
                    BridgeUpdateCommandId = cmdIdEl.GetRawText();
            }
            // DEV RUN SCRIPT (2026.1212.2045, §Z.6): developer_mode
            // on the heartbeat/status response is the report that
            // arms queued-script polling. Only an explicit bool
            // counts; absent/wrong-typed leaves the last report
            // (and its timestamp) alone, so the gate ages out
            // instead of being silently refreshed.
            if (doc.RootElement.TryGetProperty("developer_mode", out var devEl)
                && (devEl.ValueKind == JsonValueKind.True || devEl.ValueKind == JsonValueKind.False))
                NoteDeveloperMode(devEl.GetBoolean(), "heartbeat/status response");
        }
        catch { return; }
    }

    /// <summary>2026.1211.1540-bridge-updates-dashboard:
    /// report update status to the dashboard — POST
    /// bridge/update/report, Bearer bridge key, body
    /// {machine_id, version, status, detail, command_id}
    /// with status checking | downloading | installing |
    /// succeeded | failed | rolled_back. Called by the
    /// bridge itself before it exits for an update and on
    /// next startup from the script's marker; the update
    /// script never reports (it has no key and must never
    /// get one). Best-effort and bounded: a failed report
    /// returns false and is logged, never thrown — an
    /// update must not hang on its own status report.</summary>
    public async Task<bool> ReportBridgeUpdateAsync(string status, string? version, string? detail,
        string? commandId, CancellationToken ct = default)
    {
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["machine_id"] = _machineId ?? "",
                ["version"] = string.IsNullOrWhiteSpace(version) ? Program.Version : version.Trim(),
                ["status"] = (status ?? "").Trim().ToLowerInvariant(),
                ["detail"] = detail ?? "",
                ["command_id"] = commandId ?? "",
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var (ok, code, _) = await SendAsync(HttpMethod.Post,
                "/wp-json/c3d-shipping/v1/bridge/update/report", payload, timeout.Token);
            if (!ok)
                Program.Log($"[update] dashboard status report '{payload["status"]}' was not accepted (HTTP {(int)code}); continuing.");
            return ok;
        }
        catch (Exception ex)
        {
            Program.Log($"[update] dashboard status report '{status}' failed ({ex.Message}); continuing.");
            return false;
        }
    }

    /// <summary>CALIBRATION SETTINGS (2026.1207-
    /// calibration-controls, CONTRACT.md §F.1 / §F.47):
    /// the dashboard serves three per-printer
    /// calibration settings — `auto_calibration_enabled`
    /// (bool), `auto_calibration_interval_days` (14),
    /// `maintenance_mode` (bool) — in the
    /// machine-config `printers[]` array (contract
    /// §Q.1). The dashboard owns the 14-day trigger
    /// and the maintenance note: it queues a
    /// `calibrate` control when a printer is due and
    /// idle, and sets/clears the note from the
    /// bridge's calibrating / last_calibration_unix
    /// reports. The bridge NEVER invents its own
    /// 14-day timer and never owns maintenance mode.
    /// Per the canonical contract the bridge does NOT
    /// read these settings yet (same precedent as
    /// `debug_capture_minutes` / `home_power_allowed`):
    /// nothing in this build acts on them, and no
    /// call site feeds this parser — it is staged
    /// here, harness-pinned, for the future build
    /// that wires machine-config `printers[]`. The
    /// parse is tolerant: the settings ride a
    /// `printers` element — an object keyed by
    /// printer name/serial, or an array of objects
    /// carrying printer_name / printer_serial / name —
    /// and a body without them simply yields no
    /// settings. Defaults: disabled, 14 days, not in
    /// maintenance mode — never assumed on.</summary>
    public sealed record CalibrationSettings(bool AutoCalibrationEnabled, int AutoCalibrationIntervalDays, bool MaintenanceMode);

    private readonly ConcurrentDictionary<string, CalibrationSettings> _calibrationSettings = new(StringComparer.OrdinalIgnoreCase);

    public static readonly CalibrationSettings DefaultCalibrationSettings = new(false, 14, false);

    public CalibrationSettings CalibrationSettingsFor(string printerName) =>
        string.IsNullOrWhiteSpace(printerName) ? DefaultCalibrationSettings
        : _calibrationSettings.TryGetValue(printerName.Trim(), out var s) ? s : DefaultCalibrationSettings;

    /// <summary>2026.1207-calibration-controls: parse the
    /// dashboard-served per-printer calibration settings
    /// out of a heartbeat/status response body. Pure, so
    /// the harness pins it. A missing `printers`
    /// element, a printer entry without the fields, or
    /// a non-number interval all read as "no settings
    /// for that printer" — never throws, never invents
    /// a setting. The interval defaults to 14 when the
    /// dashboard serves no usable number.</summary>
    internal static Dictionary<string, CalibrationSettings> ParseCalibrationSettings(JsonElement root)
    {
        var out_ = new Dictionary<string, CalibrationSettings>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!root.TryGetProperty("printers", out var printers)) return out_;
            IEnumerable<JsonElement> entries;
            if (printers.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in printers.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                        ParseCalibrationSettingsEntry(prop.Name, prop.Value, out_);
                }
                return out_;
            }
            if (printers.ValueKind != JsonValueKind.Array) return out_;
            entries = printers.EnumerateArray();
            foreach (var el in entries)
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var key = "";
                foreach (var nameField in new[] { "printer_name", "printer_serial", "name" })
                {
                    if (el.TryGetProperty(nameField, out var nv) && nv.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nv.GetString()))
                    {
                        key = nv.GetString()!;
                        break;
                    }
                }
                if (key.Length == 0) continue;
                ParseCalibrationSettingsEntry(key, el, out_);
            }
        }
        catch
        {
            return out_;
        }
        return out_;
    }

    private static void ParseCalibrationSettingsEntry(string key, JsonElement el, Dictionary<string, CalibrationSettings> out_)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var enabled = el.TryGetProperty("auto_calibration_enabled", out var e)
            && (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False) && e.GetBoolean();
        var interval = 14;
        if (el.TryGetProperty("auto_calibration_interval_days", out var iv) && iv.ValueKind == JsonValueKind.Number
            && iv.TryGetInt32(out var days) && days > 0)
            interval = days;
        var maintenance = el.TryGetProperty("maintenance_mode", out var m)
            && (m.ValueKind == JsonValueKind.True || m.ValueKind == JsonValueKind.False) && m.GetBoolean();
        out_[key.Trim()] = new CalibrationSettings(enabled, interval, maintenance);
    }

    /// <summary>KEY AUTO-RESYNC (2026.1105, owner rule: a key that
    /// expires must be grabbed automatically before it expires,
    /// never stall on a stale key, never need a manual re-copy).
    /// The bridge key has no time-based expiry — it is valid
    /// until rotated or revoked — so "before it expires" means
    /// before a rotation/revoke breaks polling (Nov 5, 18:53:
    /// a rotated key stalled job polling for hours because the
    /// bridge never adopted the new one). Server side, when the
    /// dashboard rotates the key, the old key becomes the
    /// previous key and every heartbeat/status response carries
    /// the current key as "new_key" — but only while the bridge
    /// still authenticates with the previous key. This adopts
    /// that new key the first time it arrives. Persist FIRST,
    /// then switch in memory: if the store fails, the in-memory
    /// key is left alone, so a restart still finds the old key
    /// on disk and the next heartbeat carries new_key again —
    /// the adoption retries instead of stranding the bridge on
    /// a key the dashboard has already retired. Only called
    /// with a successful response body (a 401/error body never
    /// carries new_key). The key VALUE is never logged, never
    /// echoed, never in an exception message — only that an
    /// adoption happened. The farm/jobs and bridge/jobs
    /// endpoints do NOT carry new_key (the dashboard merges it
    /// only into heartbeat/status), so no adoption check is
    /// needed there. A revoke answers 401 with no key, so a
    /// revoked bridge still needs a manual rekey — by design,
    /// this patch does not change that.</summary>
    private void AdoptRotatedKey(string body)
    {
        if (string.IsNullOrEmpty(_apiKey)) return; // no key to rotate from
        string? candidate;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("new_key", out var el) || el.ValueKind != JsonValueKind.String) return;
            candidate = el.GetString();
        }
        catch { return; } // unreadable body: not a rotation, ignore silently
        if (!IsValidRotatedKey(candidate)) return;
        if (string.Equals(candidate, _apiKey, StringComparison.Ordinal)) return;
        try
        {
            Config.StoreKey(candidate);
        }
        catch (Exception ex)
        {
            Program.Log($"WARNING: dashboard sent a rotated bridge key but it could not be stored ({ex.Message}); keeping the old key — the next heartbeat will carry the new key again.");
            return;
        }
        UpdateKey(candidate);
        Program.Log("Bridge API key rotated by the dashboard; new key adopted and stored. Job polling continues with the new key.");
    }

    /// <summary>Dashboard keys are bin2hex(random_bytes(32)):
    /// exactly 64 lowercase hex chars. Anything else is not a
    /// key the dashboard generated — never adopt it, so a
    /// malformed or hostile response can never corrupt the key
    /// file.</summary>
    private static bool IsValidRotatedKey([NotNullWhen(true)] string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length != 64) return false;
        foreach (var ch in candidate)
        {
            var ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, _baseUrl + path);
        if (!string.IsNullOrEmpty(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        return req;
    }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B10): only a 404 whose body carries WordPress's
    /// rest_no_route code may say "not installed yet". Any other
    /// 404 (e.g. the plugin deactivated mid-deploy, when every
    /// route 404s) logs the URL + status + a body snippet
    /// instead of misdiagnosing version skew. Pure, so the
    /// harness pins it.</summary>
    public static bool IsWordPressNoRoute(string? body)
        => !string.IsNullOrWhiteSpace(body) && body!.Contains("rest_no_route", StringComparison.Ordinal);

    public static string NotInstalledProblem(string? body, string endpointLabel)
        => IsWordPressNoRoute(body)
            ? $"Dashboard {endpointLabel} endpoints are not installed yet."
            : $"Dashboard {endpointLabel} answered 404 (not a rest_no_route — the route exists but the plugin is not serving it right now, e.g. mid-deploy): {Trim(body ?? "")}";

    /// <summary>Send a request. Returns (ok, status, body). A 401 sets
    /// KeyRejected and is reported, never retried in a tight loop.
    /// A 404 means the dashboard-side bridge endpoints are not
    /// installed yet (they ship in a later plugin update) — the
    /// caller reports that plainly instead of treating it as a
    /// printer problem.</summary>
    private async Task<(bool Ok, HttpStatusCode Status, string Body)> SendAsync(
        HttpMethod method, string path, object? body, CancellationToken ct, bool longTimeout = false)
    {
        // SLICE REPORT TIMEOUT (2026.1116.1538): a
        // longTimeout call rides the 10-minute client
        // instead of the shared 30 s one. Only
        // ReportSliceAsync asks for it.
        var client = longTimeout ? _httpLarge : _http;
        try
        {
            using var res = await client.SendAsync(Request(method, path, body), ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            // AUTHORIZED BRIDGES (2026.1203.1790): a
            // pending (403) or revoked (401) gate is NOT a
            // rejected key. A revoked bridge keeps polling
            // (the polls normalize to empty) so it resumes
            // the moment Marlena re-approves it — setting
            // _keyRejected here would stop job polling
            // outright and the bridge would never notice the
            // re-approval. A plain 401 (no revoked code)
            // still sets _keyRejected, as before.
            var gate = ParseAuthorizationGate(res.StatusCode, text);
            if (gate is not null)
            {
                string? gateMessage = null;
                try
                {
                    using var gateDoc = JsonDocument.Parse(text);
                    if (gateDoc.RootElement.TryGetProperty("message", out var gm)
                        && gm.ValueKind == JsonValueKind.String)
                        gateMessage = gm.GetString();
                }
                catch { /* no message in the body — the default wording stands */ }
                SetAuthorizationStatus(gate, gateMessage);
            }
            else if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                _keyRejected = true;
            }
            LogDebugOutbound(method, path, body, (int)res.StatusCode, text.Length);
            return (res.IsSuccessStatusCode, res.StatusCode, text);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            LogDebugOutbound(method, path, body, 0, 0);
            return (false, 0, "Request timed out.");
        }
        catch (HttpRequestException ex)
        {
            LogDebugOutbound(method, path, body, 0, 0);
            return (false, 0, $"Could not reach the dashboard: {ex.Message}");
        }
    }

    /// <summary>DEBUG MODE (2026.1119.1754): log one outbound
    /// call — request body truncated, response as status +
    /// byte count only. Response bodies are NEVER logged
    /// (dashboard replies can carry printer LAN access codes).
    /// No-op while capture is off.</summary>
    private void LogDebugOutbound(HttpMethod method, string path, object? body, int statusCode, long responseBytes)
    {
        if (!DebugCapture.IsActive) return;
        string? reqJson = null;
        if (body is not null)
        {
            try { reqJson = JsonSerializer.Serialize(body, JsonOptions); }
            catch { reqJson = "(unserializable body)"; }
        }
        DebugCapture.LogOutbound(method.Method, path, reqJson, statusCode, responseBytes);
    }

    /// <summary>MULTI-BRIDGE (2026.1108): slice_status is the
    /// live slice state ("idle" / "busy") the slice_machine
    /// block reports, so the dashboard knows this machine is
    /// free to take the next slice job. In legacy mode (no
    /// machine_id) the block is omitted entirely and the
    /// heartbeat is byte-for-byte today's.</summary>
    public async Task<bool> HeartbeatAsync(CancellationToken ct, string? sliceStatus = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["bridge_name"] = _bridgeName,
            ["version"] = Program.Version,
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            // SYSTEM IDENTITY (2026.1203.1790, contract
            // §D.5): this PC's system serial + primary local
            // IPv4, on every heartbeat, so the dashboard can
            // dedupe a re-register on the serial instead of
            // adding a "-2" record, and update the IP when it
            // changes (DHCP). The IP is re-evaluated on every
            // heartbeat (never cached); the serial is stable
            // per bridge run. Empty serial = the dashboard
            // falls back to hostname matching.
            ["system_serial"] = SystemIdentity.SystemSerial,
            ["ip_address"] = SystemIdentity.LocalIpAddress,
        };
        var block = SliceMachineBlock(sliceStatus);
        if (block is not null) payload["slice_machine"] = block;
        // SHOP AI CHAT RELAY (2026.1210, contract §Z.4): Ollama
        // presence rides the heartbeat too. The tags call is
        // cached ~60 s in OllamaClient, so a heartbeat never
        // blocks on it, and a down Ollama never fails the
        // heartbeat — it just reports offline.
        var (ollamaOnline, ollamaModels) = await OllamaPresenceAsync();
        payload["ollama_online"] = ollamaOnline;
        payload["ollama_models"] = ollamaModels;
        // SHARED LOG / HANDOFF GATE (2026.1212.1803): this PC's
        // Qwen hardware report rides the heartbeat too — the
        // dashboard's hardware_capable leg is judged from it.
        // Probe is cached (GPU 10 min, Ollama presence ~60 s) and
        // never throws or downloads a model.
        payload["qwen_hardware"] = await QwenHardwareGate.ProbeAsync();
        var (ok, _, body) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/bridge/heartbeat", payload, ct);
        if (ok)
        {
            AdoptRotatedKey(body);
            ReadMachineConfigVersion(body);
            ReadScriptsVersion(body);
            ReadBridgeUpdateInfo(body);
            ReadAuthorizationStatus(body);
        }
        return ok;
    }

    /// <summary>The slice_machine heartbeat block, or null in
    /// legacy mode (no machine_id configured) — the caller
    /// omits the key entirely then, so the dashboard sees
    /// exactly today's heartbeat.</summary>
    private object? SliceMachineBlock(string? sliceStatus)
    {
        if (_machineId is null || _config is null) return null;
        return MachineInfo.BuildSliceMachineBlock(_machineId, _machineName, _config, sliceStatus, ScriptsVersionProvider?.Invoke() ?? 0);
    }

    /// <summary>2026.1122.1760-heater-real-state: the
    /// control commands this bridge build can execute,
    /// sent as `capabilities` on every status push so the
    /// dashboard can detect a feature for real instead of
    /// parsing the version string (the push already
    /// carries `version` — the dashboard stores it — but
    /// a capability list is explicit: a dashboard that
    /// sees `ams_dry_start` here knows this bridge sends
    /// live `dry_status` and executes drying, whatever
    /// the version string says). Bridge-build level, not
    /// per-printer: a command listed here runs on the
    /// brands that support it (the per-brand gates live
    /// in FarmPoller — e.g. `set_flow` is U1-only). `power`
    /// is deliberately ABSENT: no verified power path
    /// exists on any brand, so it is never claimed as a
    /// capability. `home` is listed: it executes behind
    /// the owner-approved `home_power_allowed` flag.</summary>
    internal static readonly string[] BridgeCapabilities = new[]
    {
        "lights", "lights_off", "home", "reboot",
        "load_filament", "unload_filament",
        "ams_dry_start", "ams_dry_stop",
        "set_temp", "set_fan", "set_speed", "set_flow",
        "skip_object", "exclude_object", "clear_error",
        "calibrate", "emergency_stop", "restart",
        // 2026.1207.2349-calibration-controls (contract
        // §F.47 / §D.1): `calibrate_u1` is the token the
        // bridge lists when its build executes `calibrate`
        // on the U1. Bare `calibrate` has been in this
        // list since 1760 while the bridge executed it
        // Bambu-only, so it proves nothing about the U1
        // and the dashboard's U1 Calibrate gate reads
        // ONLY `calibrate_u1`. Per-brand gates live in
        // FarmPoller as always.
        "calibrate_u1",
        "firmware_restart", "set_z_offset", "motors_off",
        "set_filament_record", "raw_gcode",
        // 2026.1202.1785-fleet-hub-parity: Bambu AMS /
        // external-spool filament set (G2/G3) and the
        // bed-clear confirm (G11). Both are Bambu-only;
        // the per-brand gates live in FarmPoller.
        "set_filament", "bed_clean",
        // 2026.1203.1790-install-slicers: install / update
        // the three slicers on demand (contract §F.1).
        // Machine-level, no printer — the per-command
        // handling lives in FarmPoller, before adapter
        // resolution.
        "install_slicers",
        // 2026.1207.1648-farm-discovery-offline (contract
        // §F.18): run a network scan on demand (farm control
        // `scan_now`). Machine-level, no printer.
        "scan_now",
        // 2026.1206.1809-firmware-push: push a Paxx
        // firmware .bin to an idle U1 (contract §V). The
        // dashboard reads this first for the push button,
        // with the stored bridge version (>= 2026.1206.1809)
        // as the fallback for bridges that never sent a list.
        "firmware_push",
        // BRIDGE V2a (2026.1207, contract §F.27/§F.28/
        // §F.30/§F.32/§F.33): the offline-first queue (dispatch
        // from stored jobs + outbox when the site is down),
        // spool tracking (remaining grams per tray, warn
        // before a start the spool cannot finish), wear
        // leveling (print-hours per printer, fewest first),
        // batch mode (copies spread across printers), and
        // bounded parallel slicing (2 at a time). The
        // dashboard reads these first for the matching
        // displays; version >= this build is the fallback.
        "offline_queue", "spool_tracking", "batch_mode",
        "parallel_slice",
        // BRIDGE V2b (2026.1207, contract §F.37–§F.46):
        // first-layer inspection report, photo per print,
        // temperature watch (pause + alert), Wi-Fi signal in
        // the status push, printer storage warn/prune,
        // tray quick actions (pause/resume/cancel), maintenance
        // hours, timelapse per print, chamber check for ABS/ASA,
        // and the guided first-run setup. The dashboard reads
        // these first for the matching displays; version >=
        // this build is the fallback.
        "first_layer_report", "job_photo", "temperature_watch",
        "wifi_signal", "printer_storage", "tray_quick_actions",
        "maintenance_hours", "timelapse", "chamber_check",
        "guided_setup", "drop_all_reset", "restart_bridge",
    };

    /// <summary>SHOP AI CHAT RELAY (2026.1210, contract §Z.4):
    /// Ollama presence for the heartbeat / status push. Never
    /// throws and never blocks the push: a tags failure reads
    /// as offline with no models, and the push goes out either
    /// way.</summary>
    private static async Task<(bool Online, List<string> Models)> OllamaPresenceAsync()
    {
        try
        {
            return await OllamaClient.GetPresenceAsync();
        }
        catch
        {
            return (false, new List<string>());
        }
    }

    public async Task<bool> PushStatusAsync(IReadOnlyList<PrinterStatus> printers, int queueLength, CancellationToken ct, string? sliceStatus = null, DiskSnapshot? disk = null)
    {
        // SHOP AI CHAT RELAY (2026.1210, contract §Z.4): Ollama
        // presence for the status push — cached ~60 s in
        // OllamaClient, so a push never hammers Ollama, and a
        // down Ollama never blocks the push.
        var (ollamaOnline, ollamaModels) = await OllamaPresenceAsync();
        var payload = new Dictionary<string, object?>
        {
            ["bridge_name"] = _bridgeName,
            ["version"] = Program.Version,
            // SYSTEM IDENTITY (2026.1203.1790, contract
            // §D.5): same two fields as the heartbeat —
            // the status push runs every ~30 seconds, so the
            // dashboard learns a changed (DHCP) IP here
            // first, and a re-register dedupes on the
            // serial here too.
            ["system_serial"] = SystemIdentity.SystemSerial,
            ["ip_address"] = SystemIdentity.LocalIpAddress,
            // 2026.1122.1760-heater-real-state: capability
            // list (see BridgeCapabilities) — the dashboard
            // detects drying / control support from this,
            // not from parsing the version string.
            ["capabilities"] = BridgeCapabilities,
            ["queue_length"] = queueLength,
            // 2026.1207.1648 (§F.25): true when every configured
            // printer is offline (or there are no printers) —
            // the dashboard holds jobs with the plain reason
            // "all printers offline" instead of leaving them
            // PRINTING STALE. The per-printer `state` fields
            // above stay the source of truth per printer.
            ["all_printers_offline"] = printers.Count == 0 ||
                printers.All(p => string.Equals(p.State, "offline", StringComparison.OrdinalIgnoreCase)),
            // DISK WATCH (Bridge V2a, §F.35): the drive the
            // bridge works on, as the dashboard sees it.
            // Null when the drive could not be read — the
            // keys are then absent, never guessed numbers.
            ["disk_free_bytes"] = disk?.FreeBytes,
            ["disk_total_bytes"] = disk?.TotalBytes,
            ["disk_state"] = disk?.State ?? "unknown",
            // SHOP AI CHAT RELAY (2026.1210, contract §Z.4):
            // Ollama presence — true when the tags call
            // answered, with the installed model names ([] when
            // Ollama is down). The dashboard stores both with
            // the push time; the AI Chat tab's model picker
            // lists exactly these models.
            ["ollama_online"] = ollamaOnline,
            ["ollama_models"] = ollamaModels,
            // SHARED LOG / HANDOFF GATE (2026.1212.1803): same
            // qwen_hardware block as the heartbeat.
            ["qwen_hardware"] = await QwenHardwareGate.ProbeAsync(),
            ["printers"] = printers.Select(p => new
            {
                    name = p.Name,
                    type = p.Type,
                    ip = p.Ip,
                    // 2026.1109.0163-serial-ams-fix: the printer
                    // serial. The dashboard already reads it in
                    // the status handler and keys live rows
                    // serial-first, but the projection never sent
                    // it — so a live row with no serial keyed by
                    // IP and never merged with the serial-keyed
                    // manual record, and the card read UNKNOWN
                    // forever. Every adapter populates Serial
                    // (Bambu serial / Moonraker hostname).
                    serial = p.Serial,
                    // 2026.1202.0319-watchtower-phase2 (gap
                    // #21): the printer model as the bridge
                    // determines it (CONTRACT.md §D.2) — "P2S"
                    // / "X2D" from the Bambu serial prefix,
                    // "" when unknown. Never the config Type.
                    model = p.Model,
                    status = p.State,
                    state = p.State,
                    // AUTO-START BUILD: the printer's own raw
                    // state word, verbatim, so a finish word
                    // survives beside the mapped status.
                    native_state = p.NativeState,
                    progress_percent = p.ProgressPercent,
                    remaining_seconds = p.RemainingSeconds,
                    // PRINT HOURS (Bridge V2a, §F.30): accumulated
                    // printing hours for wear leveling + maintenance.
                    // The basis says what the number is
                    // ("accumulated" = counted by this bridge since
                    // tracking started, NOT the printer's lifetime
                    // odometer; "printer_total" = the printer's own
                    // lifetime figure, U1 only, V2b).
                    print_hours = p.PrintHours,
                    print_hours_basis = p.PrintHoursBasis,
                    // PRINTER STORAGE + WI-FI + FIRST-LAYER LIDAR
                    // (Bridge V2b, §F.40/§F.42/§F.37): the
                    // printer's own free/total storage (null =
                    // not reported), the SSDP Wi-Fi signal
                    // (null = never heard), and the model-derived
                    // lidar capability (null = unknown model).
                    storage_free_bytes = p.StorageFreeBytes,
                    storage_total_bytes = p.StorageTotalBytes,
                    storage_state = p.StorageState,
                    wifi_signal_dbm = p.WifiSignalDbm,
                    wifi_signal_observed_unix = p.WifiSignalObservedUnix,
                    first_layer_lidar = p.FirstLayerLidar,
                    current_job_key = p.CurrentJobKey,
                    // Drop-all & reset (2026.1212.1101): last
                    // reset time/reason/result/step, drain
                    // countdown target, health score inputs.
                    reset_last_unix = ResetLadderState.For(p.Name) is { } rs ? new DateTimeOffset(rs.AtUtc).ToUnixTimeSeconds() : 0,
                    reset_last_reason = ResetLadderState.For(p.Name)?.Reason ?? "",
                    reset_last_result = ResetLadderState.For(p.Name)?.Result ?? "",
                    reset_last_step = ResetLadderState.For(p.Name)?.Step ?? 0,
                    reset_drain_until_unix = ResetLadderState.For(p.Name) is { } rd && rd.DrainUntilUtc > DateTime.UtcNow ? new DateTimeOffset(rd.DrainUntilUtc).ToUnixTimeSeconds() : 0,
                    ftps_failures_hour = FtpsHealth.CountsFor(p.Serial, p.Name, p.Ip).Failures,
                    ftps_stalls_hour = FtpsHealth.CountsFor(p.Serial, p.Name, p.Ip).Stalls,
                    ftps_silence_until_unix = C3DBridge.Printers.FtpsPool.SilenceUntilForReport(p.Serial, p.Name, p.Ip) is { } fsu ? new DateTimeOffset(fsu).ToUnixTimeSeconds() : 0,
                    health_score = ResetLadderState.HealthScoreForState(p.State, FtpsHealth.CountsFor(p.Serial, p.Name, p.Ip).Failures, FtpsHealth.CountsFor(p.Serial, p.Name, p.Ip).Stalls, 0),
                    detail = p.Detail,
                    // FLEET-HUB PARITY GAP G4 (2026.1202.1785):
                    // the fault codes the printer currently
                    // reports + their plain-language Bambu Wiki
                    // descriptions. The status push never
                    // carried the codes before (only the
                    // terminal job report did) — the codes ride
                    // here too now, because a description
                    // without its code is unpaired. Older
                    // dashboards ignore unknown fields, so
                    // this is backward compatible.
                    hms_codes = p.HmsCodes,
                    hms_full_codes = p.HmsFullCodes,
                    print_error = FormatPrintError(p.PrintError == 0 ? null : p.PrintError),
                    fault_summary = p.FaultSummary,
                    hms_descriptions = p.HmsDescriptions,
                    print_error_description = p.PrintErrorDescription,
                    // 2026.1112.2143-printer-access-codes — the
                    // bridge's LAN-code verdict for this printer
                    // (contract §D.2 / §R.2), so the dashboard can
                    // name the printer that needs a code.
                    access_code_status = p.AccessCodeStatus,
                    // AUTO-START BUILD: per-tray slots ride
                    // inside ams (the dashboard already reads
                    // ams.slots); light_state rides top-level
                    // (the dashboard already reads it).
                    ams = new
                    {
                        known = p.Ams.Known,
                        material = p.Ams.Material,
                        color = p.Ams.Color,
                        detail = p.Ams.Detail,
                        slots = p.Ams.Slots.Select(s => new
                        {
                            slot = s.Slot,
                            material = s.Material,
                            color = s.Color,
                            // U1 STALE-RFID HARDENING
                            // (2026.1206.1808-u1-rfid-hardening,
                            // CONTRACT.md §F.3): the stale flag
                            // (untagged slot inherited a tagged
                            // head's identity — material/colour
                            // cleared to "") and the corrected
                            // flag (this slot's filament comes
                            // from the operator's per-toolhead
                            // correction, not the printer's
                            // report). The dashboard reads both
                            // (0379-u1-rfid-correction).
                            stale = s.Stale,
                            corrected = s.Corrected,
                            // 2026.1204.1797-per-unit-dryer:
                            // the AMS unit this tray belongs
                            // to (0 = first unit), so the
                            // dashboard can tell which unit
                            // a slot — and a drying unit —
                            // is. Sent; the dashboard reads
                            // it since 0352-per-unit-dryer.
                            ams_id = s.AmsId,
                            // 2026.1202.1785-fleet-hub-parity
                            // (G2): the tray's RFID tag UID,
                            // verbatim. "0000000000000000" /
                            // "" = no tag. Sent; the dashboard
                            // does not read it yet.
                            tag_uid = s.TagUid,
                            // SPOOL TRACKING (Bridge V2a, §F.28):
                            // remaining filament on this tray's
                            // spool in grams (null = unknown —
                            // no starting amount was ever
                            // recorded; unknown is never 0).
                            // Sent; the dashboard does not read
                            // it yet.
                            remaining_g = s.RemainingG,
                            remaining_known = s.RemainingKnown,
                        }),
                        // AMS DRYING (2026.1120.1758): the live
                        // drying state the printer itself
                        // reports (verbatim `ams.ams[n].info`),
                        // "" when it reports none. The
                        // dashboard's own dry-session record
                        // counts time remaining; this is the
                        // printer's own word beside it. Sent;
                        // the dashboard does not read it yet.
                        dry_status = p.Ams.DryStatus,
                        // AMS DRYING, DECODED
                        // (2026.1122.1760-heater-real-state):
                        // the same unit block, decoded for
                        // the heater card — Idle/Drying state,
                        // measured temp, humidity percent,
                        // minutes remaining, and why a dry
                        // cannot start (`dry_refusals`, e.g.
                        // 8 = plug in the external AMS power
                        // adapter). "" / null when the printer
                        // reported nothing for that field.
                        // Sent; the dashboard does not read
                        // these yet.
                        dry_state = p.Ams.DryState,
                        dry_sub_status = p.Ams.DrySubStatus,
                        dry_temp = p.Ams.DryTemp,
                        dry_humidity = p.Ams.DryHumidity,
                        dry_remaining_minutes = p.Ams.DryRemainingMinutes,
                        dry_refusals = p.Ams.DryRefusals,
                        // AMS DRYING, PER UNIT
                        // (2026.1204.1797-per-unit-dryer):
                        // one decoded drying block per AMS
                        // unit that reports a drying datum
                        // — { ams_id, state, sub_status,
                        // temp, humidity,
                        // remaining_minutes, refusals } —
                        // in printer order. A unit with no
                        // datum is absent, never invented.
                        // The dashboard's per-unit
                        // assignment gate reads this list:
                        // a dry on one unit blocks only
                        // jobs that need that unit (X2D
                        // AMS-A + AMS-B heat
                        // independently). The flat dry_*
                        // fields above stay for
                        // old-dashboard compat (first unit
                        // with data). Sent; the dashboard
                        // reads it since
                        // 0352-per-unit-dryer.
                        dry_units = p.Ams.DryUnits.Select(u => new
                        {
                            ams_id = u.AmsId,
                            state = u.State,
                            sub_status = u.SubStatus,
                            temp = u.Temp,
                            humidity = u.Humidity,
                            remaining_minutes = u.RemainingMinutes,
                            refusals = u.Refusals,
                        }),
                        // GATE-AMS BUILD (2026.1105): when this
                        // AMS reading was observed, so the
                        // dashboard can show its age.
                        observed_unix = p.Ams.AmsObservedUnix,
                    },
                    light_state = p.LightState,
                    // GATE-LIGHT BUILD (2026.1105): printer-
                    // confirmed light mode + observation time,
                    // beside the bridge-executed light_state:
                    // "on" here means the printer itself
                    // reported chamber_light on, not merely
                    // that this bridge once sent ledctrl.
                    light_verified = p.LightVerified,
                    light_verified_unix = p.LightVerifiedUnix,
                    camera_available = p.CameraAvailable,
                    // LIVE CAMERA FEED (2026.1206.2219-live-feed,
                    // CONTRACT.md §LIVE-FEED): the per-printer
                    // live-feed advertisement — the MJPEG relay path
                    // on this bridge, the public tunnel bases, the
                    // go2rtc stream name, and the native feed type.
                    // relay_path is "" when this bridge cannot stream
                    // that printer (no access code / failed probe /
                    // no ffmpeg), so the dashboard shows the honest
                    // still fallback, never a fake live view.
                    live_feed = new
                    {
                        relay_path = p.LiveFeed.RelayPath,
                        tunnel_base = p.LiveFeed.TunnelBase,
                        webrtc_url = p.LiveFeed.WebrtcUrl,
                        webrtc_src = p.LiveFeed.WebrtcSrc,
                        feed_type = p.LiveFeed.FeedType,
                    },
                    // 2026.1122.1759-printer-controls: live
                    // temps / fan / motion factors for the
                    // card's Live console line + speed/flow
                    // readback (CONTRACT.md §D.2). Null when
                    // the printer did not report them — the
                    // dashboard renders those as Not reported.
                    // The projection must carry every field
                    // the dashboard reads; anything not listed
                    // here never arrives.
                    nozzle_temp = p.NozzleTemp,
                    bed_temp = p.BedTemp,
                    chamber_temp = p.ChamberTemp,
                    fan_speed = p.FanSpeed,
                    speed_factor = p.SpeedFactor,
                    extrude_factor = p.ExtrudeFactor,
                    // 2026.1122.1760-heater-real-state: Bambu
                    // live speed readback (`spd_lvl` preset
                    // 1–4 / `spd_mag` percent) — the readback
                    // for a Bambu `set_speed`, confirmed on
                    // the next push. Null when the report
                    // carried no speed fields. Sent; the
                    // dashboard does not read these yet.
                    speed_preset = p.SpeedPreset,
                    speed_percent = p.SpeedPercent,
                    // 2026.1202.1785-fleet-hub-parity (G5):
                    // live temp targets + upgrade state
                    // (CONTRACT.md §D.2). Targets are null
                    // when the printer reported none; the
                    // chamber target is always null on Bambu
                    // (no such field exists) — the Worker
                    // fills it for Moonraker heaters. The
                    // upgrade state number is verbatim; its
                    // value meanings are unverified, so the
                    // dashboard displays it raw. Sent; the
                    // dashboard does not read these yet.
                    nozzle_target_temp = p.NozzleTargetTemp,
                    bed_target_temp = p.BedTargetTemp,
                    chamber_target_temp = p.ChamberTargetTemp,
                    upgrade_new_version_state = p.UpgradeNewVersionState,
                    upgrade_new_version = p.UpgradeNewVersion,
                    upgrade_force = p.UpgradeForce,
                    // 2026.1205-farm-firmware: installed
                    // firmware version + family, live-read
                    // (CONTRACT.md §D.2). Bambu: ota sw_ver
                    // via MQTT get_version. U1: "" for these
                    // two fields (its live version arrives in
                    // u1_software_version / u1_firmware_config
                    // below). Empty stays empty, never guessed.
                    // These ride the STATUS push, not the
                    // heartbeat: HeartbeatAsync carries no
                    // per-printer data (the spec §4 "heartbeat
                    // fields" wording is wrong in wire terms).
                    // 2026.1205-0359-mixed-fleet-versions:
                    // family is DASHBOARD-derived now — the
                    // bridge no longer assigns it, so this
                    // field is sent as "" and the dashboard
                    // ignores an empty value. The raw
                    // firmware_modules array rides alongside
                    // (the dashboard prefers it and extracts
                    // ota.sw_ver itself).
                    firmware_version = p.FirmwareVersion,
                    firmware_family = p.FirmwareFamily,
                    firmware_modules = p.FirmwareModules,
                    // 2026.1207.1648-farm-discovery-offline
                    // (§F.20/§F.21): why an offline printer is
                    // unreachable (measured, never guessed) +
                    // the last-known live state (firmware/IP/
                    // filaments + last-seen time), LABELED as
                    // last-known — stale is never presented as
                    // live. last_seen_unix is 0 when never seen.
                    offline_reason = p.OfflineReason,
                    offline_reason_unix = p.OfflineReasonUnix == 0 ? (long?)null : p.OfflineReasonUnix,
                    last_seen_ip = p.LastSeenIp,
                    last_seen_unix = p.LastSeenUnix == 0 ? (long?)null : p.LastSeenUnix,
                    last_known = p.LastKnown is null ? null : new
                    {
                        firmware = p.LastKnown.Firmware,
                        ip = p.LastKnown.Ip,
                        filaments = p.LastKnown.Filaments.Select(f => new
                        {
                            slot = f.Slot,
                            material = f.Material,
                            color = f.Color,
                        }),
                        last_seen_unix = p.LastKnown.LastSeenUnix,
                    },
                    // 2026.1205-0359-mixed-fleet-versions: U1
                    // live-read firmware, raw pass-through
                    // (CONTRACT.md §D.2). u1_software_version
                    // is the Moonraker software_version string
                    // (running base firmware version);
                    // u1_firmware_config is the raw
                    // firmware-config Status block (Paxx only).
                    // The dashboard parses the base version and
                    // infers the track; the bridge never maps
                    // these to a version or a family itself.
                    u1_software_version = p.U1SoftwareVersion,
                    u1_hostname = p.U1Hostname,
                    u1_firmware_config = p.U1FirmwareConfig,
                    // 2026.1206.1809-firmware-push: per-printer
                    // SSH reachability + last push state
                    // (CONTRACT.md §V.2). U1 only — Bambu /
                    // Generic adapters leave the zero values
                    // (reachable false, error "", state "none",
                    // detail ""); false + an empty error means
                    // unprobed, never a proven failure.
                    firmware_ssh_reachable = p.FirmwareSshReachable,
                    firmware_ssh_error = p.FirmwareSshError,
                    firmware_push_state = p.FirmwarePushState,
                    firmware_push_detail = p.FirmwarePushDetail,
                    // 2026.1202.1785-fleet-hub-parity (G11):
                    // bed-confirm state + last confirmation
                    // time (CONTRACT.md §D.2 / §F.1).
                    // "unknown" / "awaiting_confirm" /
                    // "confirmed". Sent; the dashboard does
                    // not read these yet (stage-2 adds the
                    // "Confirm bed clear" button + display).
                    bed_clean_state = p.BedCleanState,
                    bed_clean_confirmed_unix = p.BedCleanConfirmedUnix,
                    // 2026.1203.1787-bed-clear-recheck: which
                    // real signal confirmed the bed —
                    // "bed_clean_control" / "print_started" /
                    // "auto_release_30min", "" when never
                    // confirmed. The dashboard names it as
                    // the provenance of its bed-clear pass.
                    bed_clean_confirmed_by = p.BedCleanConfirmedBy,
                    bed_visual_state = p.BedVisualState, bed_visual_confidence = p.BedVisualConfidence, bed_visual_reason = p.BedVisualReason, bed_visual_unix = p.BedVisualUnix, bed_visual_model = p.BedVisualModel,
                    // 2026.1207-calibration-controls: the
                    // printer's calibration lifecycle
                    // (CONTRACT.md §D.2 / §F.1) — calibrating
                    // while a run this bridge started is in
                    // flight, last_calibration_unix (UTC
                    // epoch of the last successful run, null
                    // when never), calibration_error (plain
                    // reason of the last failed run, "" when
                    // none). Sent on every status push; the
                    // dashboard owns the maintenance note
                    // and the 14-day trigger from these.
                    calibrating = p.Calibrating,
                    last_calibration_unix = p.LastCalibrationUnix,
                    calibration_error = p.CalibrationError,
                    // FLUIDD SLICE 1 FIX: the Worker overlays
                    // nozzle diameters, last-parse fields, and
                    // now thermals / printer files / job history
                    // onto PrinterStatus, but this projection
                    // previously re-listed only a subset — so
                    // every overlaid field was silently dropped
                    // before sending, and the dashboard panels
                    // could never populate. The projection must
                    // carry every field the dashboard reads;
                    // anything not listed here never arrives.
                    nozzle_diameters = p.NozzleDiameters,
                    declared_file_tool = p.DeclaredFileTool,
                    declared_tool_sequence = p.DeclaredToolSequence,
                    file_profile = p.FileProfile,
                    file_nozzle_mm = p.FileNozzleMm,
                    thermals = p.Thermals.Select(t => new
                    {
                        name = t.Name,
                        actual = t.Actual,
                        target = t.Target,
                    }),
                    printer_files = p.PrinterFiles == null ? null : p.PrinterFiles.Select(f => new
                    {
                        filename = f.Filename,
                        size = f.Size,
                        modified = f.Modified,
                    }),
                    job_history = p.JobHistory == null ? null : p.JobHistory.Select(h => new
                    {
                        filename = h.Filename,
                        status = h.Status,
                        duration = h.Duration,
                        started = h.Started,
                    }),
                    // 2026.1202.1785-fleet-hub-parity (G8):
                    // the printer's cached print files
                    // (Bambu /cache, U1 gcode store). Null
                    // = never fetched; md5 null for Bambu
                    // (no hash over FTPS). Sent; the
                    // dashboard does not read it yet.
                    cache_files = p.CacheFiles == null ? null : p.CacheFiles.Select(f => new
                    {
                        file_name = f.FileName,
                        md5 = f.Md5,
                        size_bytes = f.SizeBytes,
                    }),
                }),
            };
        // MULTI-BRIDGE (2026.1108): the status route runs the
        // same dashboard heartbeat handler, so the machine
        // block rides here too — the machine's last_seen stays
        // fresh on the 30-second status cadence, not just the
        // 60-second heartbeat. Omitted in legacy mode.
        var statusBlock = SliceMachineBlock(sliceStatus);
        if (statusBlock is not null) payload["slice_machine"] = statusBlock;
        var (ok, _, body) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/bridge/status", payload, ct);
        if (ok)
        {
            AdoptRotatedKey(body);
            ReadMachineConfigVersion(body);
            ReadScriptsVersion(body);
            ReadBridgeUpdateInfo(body);
            ReadAuthorizationStatus(body);
        }
        return ok;
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139,
    /// CONTRACT.md §Q.1): fetch the dashboard-held
    /// per-machine config — GET bridge/machine-config?
    /// machine_id=…. Follows the slice-jobs poll pattern
    /// (same Bearer key, same 404/401 handling). Returns
    /// null on any failure; the caller logs the reason and
    /// keeps the local config. In legacy mode (no
    /// machine_id) there is nothing to fetch.</summary>
    public async Task<(MachineConfig? Config, string? Problem)> GetMachineConfigAsync(CancellationToken ct)
    {
        if (_machineId is null)
            return (null, "No machine_id configured (legacy mode); machine config is not fetched.");
        var (ok, status, body) = await SendAsync(HttpMethod.Get,
            "/wp-json/c3d-shipping/v1/bridge/machine-config?machine_id=" + Uri.EscapeDataString(_machineId), null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (null, AuthorizationGateProblem(gate));
            if (status == HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "machine-config"));
            if (status == HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Machine config fetch failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            var config = JsonSerializer.Deserialize<MachineConfig>(body, JsonOptions);
            if (config is null) return (null, "Dashboard returned a machine config the bridge could not read (empty).");
            // SCRIPT VERSIONS (2026.1116.0211, contract
            // §T.3): machine-config carries the scripts
            // version too — the before-print gate reads it
            // fresh here, and the heartbeat watch reads it
            // from heartbeat/status bodies.
            if (config.ScriptsVersion > ScriptsVersionSeen) ScriptsVersionSeen = config.ScriptsVersion;
            return (config, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a machine config the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>SECOND-ADDRESS FALLBACK (2026.1129.1775,
    /// CONTRACT.md §K.3 / §F.12): fetch the dashboard-held
    /// device config — GET bridge/device-config. The
    /// dashboard returns its stored blob rows with the
    /// registry's second_address merged in (matched by
    /// serial first, then by IP; absent when none is
    /// recorded). The bridge reads ONLY ip / deviceId /
    /// serial / second_address from it (DeviceConfigPrinter)
    /// — the runtime never touches the blob's credentials.
    /// Returns null on any failure; the caller logs the
    /// reason and keeps the local config. An empty list is
    /// a valid answer (no device config stored) — the
    /// caller treats it as "nothing to merge", not an
    /// error.</summary>
    public async Task<(List<DeviceConfigPrinter>? Rows, string? Problem)> GetDeviceConfigAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get,
            "/wp-json/c3d-shipping/v1/bridge/device-config", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (null, AuthorizationGateProblem(gate));
            if (status == HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "device-config"));
            if (status == HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Device config fetch failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var rows = new List<DeviceConfigPrinter>();
            if (doc.RootElement.TryGetProperty("printers", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var row = JsonSerializer.Deserialize<DeviceConfigPrinter>(el.GetRawText(), JsonOptions);
                    if (row is not null) rows.Add(row);
                }
            }
            return (rows, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a device config the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>PRINTER ACCESS CODES (2026.1112.2143,
    /// CONTRACT.md §R): fetch one printer's dashboard-stored
    /// LAN access code — GET bridge/printer-access-code?serial=….
    /// The dashboard is the ONLY place codes live: the bridge
    /// asks here whenever it cannot connect to a Bambu printer
    /// (missing code, or login denied on a stale one). A fetched
    /// code is kept in memory until it first authenticates;
    /// the Worker then persists it to the local config as the
    /// last proven code (2026.1129.1777-access-code-persist).
    /// It is never logged (the value must not appear
    /// in any log). Returns the code, or "" with HasCode false
    /// when the dashboard has none stored for that printer.</summary>
    public async Task<(bool Ok, string? Serial, bool HasCode, string AccessCode, string Problem)>
        GetPrinterAccessCodeAsync(string serial, CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get,
            "/wp-json/c3d-shipping/v1/bridge/printer-access-code?serial=" + Uri.EscapeDataString(serial), null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (false, null, false, "", AuthorizationGateProblem(gate));
            if (status == HttpStatusCode.NotFound)
                return (false, null, false, "", NotInstalledProblem(body, "printer-access-code"));
            if (status == HttpStatusCode.Unauthorized)
                return (false, null, false, "", "Bridge API key was rejected by the dashboard.");
            return (false, null, false, "", $"Access-code fetch failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            var got = JsonSerializer.Deserialize<PrinterAccessCode>(body, JsonOptions);
            if (got is null) return (false, null, false, "", "The dashboard returned an unreadable access-code response.");
            return (true, got.Serial, got.HasCode, got.AccessCode ?? "", "");
        }
        catch (Exception ex)
        {
            return (false, null, false, "", $"Could not parse the dashboard access-code response: {ex.Message}");
        }
    }

    /// <summary>ACCESS-CODE VERIFY (2026.1129.1777,
    /// CONTRACT.md §R.4): poll GET
    /// bridge/access-code-verify-requests?machine_id=… for
    /// pending verify requests the dashboard queued when a
    /// LAN access code was typed in the Add/Edit printer
    /// form. Served only for printers this machine owns
    /// (same ownership rule as slice jobs); a request is
    /// served until it is reported or expires (15 minutes).
    /// Legacy mode (no machine_id) polls nothing — the
    /// dashboard cannot scope requests without one. The
    /// candidate code is never logged. Returns null on any
    /// failure (caller logs the reason).</summary>
    public async Task<(List<AccessCodeVerifyRequest>? Requests, string? Problem)> GetAccessCodeVerifyRequestsAsync(CancellationToken ct)
    {
        if (_machineId is null) return (new List<AccessCodeVerifyRequest>(), null);
        var url = "/wp-json/c3d-shipping/v1/bridge/access-code-verify-requests?machine_id=" + Uri.EscapeDataString(_machineId);
        var (ok, status, body) = await SendAsync(HttpMethod.Get, url, null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (null, AuthorizationGateProblem(gate));
            if (status == HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "access-code verify"));
            if (status == HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Access-code verify poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var requests = new List<AccessCodeVerifyRequest>();
            if (doc.RootElement.TryGetProperty("verify_requests", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var row = JsonSerializer.Deserialize<AccessCodeVerifyRequest>(el.GetRawText(), JsonOptions);
                    if (row is not null) requests.Add(row);
                }
            }
            return (requests, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned an access-code verify list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>ACCESS-CODE VERIFY (2026.1129.1777,
    /// CONTRACT.md §R.4): report one verify outcome — POST
    /// bridge/access-code-verify-report with verify_id,
    /// serial, ok, result, detail. ok is true exactly when
    /// result is "verified". The dashboard marks the stored
    /// code verified (with verified_at) only on a verified
    /// report; any other result records the failure and the
    /// code stays unserved on §R.1.</summary>
    public async Task<bool> ReportAccessCodeVerifyAsync(string verifyId, string serial, bool ok, string result, string detail, CancellationToken ct)
    {
        var (sent, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/bridge/access-code-verify-report",
            new
            {
                verify_id = verifyId,
                serial,
                ok,
                result,
                detail,
            }, ct);
        return sent;
    }

    /// <summary>SHOP AI CHAT RELAY (2026.1210-ai-chat-bridge-relay,
    /// CONTRACT.md §Z.2): report one chat turn — POST
    /// bridge/ai-chat-report with request_id, status (done /
    /// error), reply (verbatim from Ollama's message.content,
    /// '' on error), error ('' on done, else ollama_down /
    /// model_missing / timeout / bridge_error). A report for an
    /// unknown request_id is accepted and ignored by the
    /// dashboard. NOTE for the contract checker: this method
    /// contains ONLY the payload anonymous object — no other
    /// `new {` anywhere in it.</summary>
    public async Task<bool> ReportAiChatAsync(string requestId, string status, string reply, string error, CancellationToken ct)
    {
        var (sent, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/bridge/ai-chat-report",
            new
            {
                request_id = requestId,
                status,
                reply,
                error,
            }, ct);
        return sent;
    }


    /// <summary>QWEN LOCAL AGENT TOOLS (2026.1212.1756): create a
    /// human-approval request for one approval-class tool call —
    /// POST bridge/ai-tool-approval {request_id, tool, summary,
    /// args_json} -> {approval_id, status}. Returns approval_id
    /// null (with the plain problem) on any failure; the caller
    /// fails closed and skips the action.</summary>
    public async Task<(string? ApprovalId, string Status, string? Problem)> CreateAiToolApprovalAsync(
        string requestId, string tool, string summary, string argsJson, CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Post,
            "/wp-json/c3d-shipping/v1/bridge/ai-tool-approval",
            new
            {
                request_id = requestId,
                tool,
                summary,
                args_json = argsJson,
            }, ct);
        if (!ok)
            return (null, "", status == HttpStatusCode.NotFound
                ? NotInstalledProblem(body, "AI tool approval")
                : $"approval create answered {(int)status}");
        return ParseAiToolApproval(body);
    }

    /// <summary>QWEN LOCAL AGENT TOOLS (2026.1212.1756): poll one
    /// approval — GET bridge/ai-tool-approval?approval_id= ->
    /// {approval_id, status pending/approved/denied/expired}.
    /// Status is "" with a problem on any failure; the caller
    /// keeps waiting until its deadline and never executes on
    /// uncertainty.</summary>
    public async Task<(string Status, string? Problem)> GetAiToolApprovalAsync(
        string approvalId, CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get,
            "/wp-json/c3d-shipping/v1/bridge/ai-tool-approval?approval_id=" +
            Uri.EscapeDataString(approvalId), null, ct);
        if (!ok) return ("", $"approval poll answered {(int)status}");
        var (_, parsedStatus, problem) = ParseAiToolApproval(body);
        return (parsedStatus, problem);
    }

    private static (string? ApprovalId, string Status, string? Problem) ParseAiToolApproval(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            string? approvalId = null;
            if (doc.RootElement.TryGetProperty("approval_id", out var idEl))
            {
                approvalId = idEl.ValueKind switch
                {
                    JsonValueKind.String => idEl.GetString(),
                    JsonValueKind.Number => idEl.GetRawText(),
                    _ => null,
                };
            }
            var status = doc.RootElement.TryGetProperty("status", out var statusEl) &&
                         statusEl.ValueKind == JsonValueKind.String
                ? statusEl.GetString() ?? ""
                : "";
            return (approvalId, status, null);
        }
        catch (Exception ex)
        {
            return (null, "", "approval reply could not be read: " + ex.Message);
        }
    }

    /// <summary>QWEN LOCAL AGENT TOOLS (2026.1212.1756): POST the
    /// turn's tool audit — bridge/ai-tool-audit {request_id,
    /// entries:[{at, tool, action_class, outcome, summary}]}.
    /// Best effort; the local JSONL is the fallback record.</summary>
    public async Task<bool> PostAiToolAuditAsync(
        string requestId, IReadOnlyList<AiToolAuditEntry> entries, CancellationToken ct)
    {
        var (sent, _, _) = await SendAsync(HttpMethod.Post,
            "/wp-json/c3d-shipping/v1/bridge/ai-tool-audit",
            new
            {
                request_id = requestId,
                entries,
            }, ct);
        return sent;
    }

    /// <summary>QWEN LOCAL AGENT TOOLS (2026.1212.1756): generic
    /// dashboard call for the dashboard_api tool, riding the same
    /// Bearer key / base URL / SendAsync as every bridge route.
    /// bodyJson is passed through as parsed JSON (never a raw
    /// string body). Returns (ok, HTTP status, response body).</summary>
    public async Task<(bool Ok, int Status, string Body)> DashboardApiAsync(
        string method, string path, string? bodyJson, CancellationToken ct)
    {
        var httpMethod = method.Trim().ToUpperInvariant() switch
        {
            "GET" => HttpMethod.Get,
            "POST" => HttpMethod.Post,
            "PUT" => HttpMethod.Put,
            "PATCH" => HttpMethod.Patch,
            "DELETE" => HttpMethod.Delete,
            _ => null,
        };
        if (httpMethod is null) return (false, 0, "Unsupported method: " + method);
        object? body = null;
        if (!string.IsNullOrWhiteSpace(bodyJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(bodyJson);
                body = doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                return (false, 0, "body_json is not valid JSON: " + ex.Message);
            }
        }
        var (ok, status, text) = await SendAsync(httpMethod, path, body, ct);
        return (ok, (int)status, text);
    }

    /// <summary>SHARED LOG (2026.1212.1803): fetch shared-log
    /// entries after since_id — GET bridge/agent-log?since_id=
    /// &amp;limit= -> {entries, marker_qwen}. Entries null with a
    /// plain problem on any failure (404 = routes not installed
    /// yet); the caller treats the log as best-effort context and
    /// never fails a chat turn on it.</summary>
    public async Task<(List<AgentLogEntry>? Entries, long MarkerQwen, string? Problem)> GetAgentLogAsync(
        long sinceId, int limit, CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get,
            "/wp-json/c3d-shipping/v1/bridge/agent-log?since_id=" + sinceId +
            "&limit=" + Math.Clamp(limit, 1, 200), null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<AgentLogEntry>(), 0, AuthorizationGateProblem(gate));
            return (null, 0, status == HttpStatusCode.NotFound
                ? NotInstalledProblem(body, "agent shared-log")
                : $"agent-log fetch answered {(int)status}");
        }
        try
        {
            var (entries, marker) = AgentSharedLogStore.ParseLogResponse(body);
            return (entries, marker, null);
        }
        catch (Exception ex)
        {
            return (null, 0, "agent-log reply could not be read: " + ex.Message);
        }
    }

    /// <summary>SHARED LOG (2026.1212.1803): append one entry as
    /// Qwen — POST bridge/agent-log {author:"qwen", kind, text,
    /// status, refs} -> {entry}. Entry null with the plain
    /// problem on failure; callers log ids/outcomes only, never
    /// the text.</summary>
    public async Task<(AgentLogEntry? Entry, string? Problem)> PostAgentLogAsync(
        string kind, string text, string status, object? refs, CancellationToken ct)
    {
        var (ok, httpStatus, body) = await SendAsync(HttpMethod.Post,
            "/wp-json/c3d-shipping/v1/bridge/agent-log",
            new
            {
                author = "qwen",
                kind,
                text,
                status,
                refs,
            }, ct);
        if (!ok)
            return (null, httpStatus == HttpStatusCode.NotFound
                ? NotInstalledProblem(body, "agent shared-log")
                : $"agent-log post answered {(int)httpStatus}");
        return (AgentSharedLogStore.ParseEntryResponse(body), null);
    }

    /// <summary>SHARED LOG (2026.1212.1803): advance Qwen's read
    /// marker — POST bridge/agent-log-marker {agent:"qwen",
    /// entry_id}. Best effort; the local markers file is written
    /// regardless (Qwen did read the entries).</summary>
    public async Task<bool> PostAgentLogMarkerAsync(long entryId, CancellationToken ct)
    {
        var (sent, _, _) = await SendAsync(HttpMethod.Post,
            "/wp-json/c3d-shipping/v1/bridge/agent-log-marker",
            new
            {
                agent = "qwen",
                entry_id = entryId,
            }, ct);
        return sent;
    }

    /// <summary>HANDOFF (2026.1212.1803): queued commands targeted
    /// at Qwen plus the gate fields — GET bridge/agent-commands
    /// -> {commands, tools_enabled, suggest_only, developer_mode,
    /// hardware_capable}. Null with a plain problem on failure; an
    /// authorization gate reads as no commands.</summary>
    public async Task<(AgentCommandsResult? Result, string? Problem)> GetAgentCommandsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get,
            "/wp-json/c3d-shipping/v1/bridge/agent-commands", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new AgentCommandsResult(), AuthorizationGateProblem(gate));
            return (null, status == HttpStatusCode.NotFound
                ? NotInstalledProblem(body, "agent handoff")
                : $"agent-commands poll answered {(int)status}");
        }
        try
        {
            var result = AgentSharedLogStore.ParseCommandsResponse(body);
            // DEV RUN SCRIPT (§Z.6): an explicit developer_mode in
            // this envelope is also a report that arms/disarms
            // queued-script polling. Absent field = no report
            // (ParseCommandsResponse defaults it false, which must
            // not be mistaken for an explicit off).
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("developer_mode", out var devEl) &&
                    devEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    NoteDeveloperMode(devEl.GetBoolean(), "agent-commands envelope");
            }
            catch { /* the commands parse already succeeded; the gate note is best-effort */ }
            return (result, null);
        }
        catch (Exception ex)
        {
            return (null, "agent-commands reply could not be read: " + ex.Message);
        }
    }

    /// <summary>HANDOFF (2026.1212.1803): report one command —
    /// POST bridge/agent-command-report {command_id, status
    /// claimed|done|failed, result}. commandId echoes the id in
    /// the shape the dashboard served it (number or string). A
    /// failed "claimed" report means the command is NOT run: an
    /// unclaimed command could be taken by another bridge.</summary>
    public async Task<bool> ReportAgentCommandAsync(
        JsonElement commandId, string status, string result, CancellationToken ct)
    {
        var (sent, _, _) = await SendAsync(HttpMethod.Post,
            "/wp-json/c3d-shipping/v1/bridge/agent-command-report",
            new
            {
                command_id = commandId,
                status,
                result,
            }, ct);
        return sent;
    }

    /// <summary>DEV RUN SCRIPT (2026.1212.2045-dev-run-script,
    /// contract §Z.6): poll queued-run METADATA — GET
    /// bridge/dev-run-script/poll?machine_id= -> {developer_mode,
    /// authorization_status, machine_id, runs:[{run_id,
    /// target_machine_id, script_language, script_sha256,
    /// timeout_seconds, destructive, destructive_reasons,
    /// approved, status, created_at, expires_at}]}. The
    /// poller calls this ONLY after the dashboard has reported
    /// developer_mode = true (heartbeat/status or agent-commands);
    /// the envelope's own developer_mode is recorded here and
    /// re-checked by the poller before any claim. Script text is
    /// never in the poll answer — it arrives from the claim.
    /// An authorization gate reads as no runs.</summary>
    /// DEV AI BOX (contract \u00a7Z.7): poll/post multi-AI chat as the
    /// built-in qwen participant via bridge key. Dashboard refuses
    /// when developer mode is off.
    public async Task<(string? Body, string? Problem)> PollDevAiBoxAsync(string room, long sinceId, CancellationToken ct)
    {
        var path = "/wp-json/c3d-shipping/v1/dev-ai-box/messages?room=" + Uri.EscapeDataString(room) + "&since_id=" + sinceId;
        var (ok, status, body) = await SendAsync(HttpMethod.Get, path, null, ct);
        return ok ? (body, null) : (null, $"dev-ai-box poll answered {(int)status}");
    }
    public async Task<(string? Body, string? Problem)> PostDevAiBoxAsync(string room, string text, CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/dev-ai-box/messages", new { room, body = text }, ct);
        return ok ? (body, null) : (null, $"dev-ai-box post answered {(int)status}");
    }

    public async Task<(DevScriptsResult? Result, string? Problem)> PollDevRunScriptAsync(CancellationToken ct)
    {
        var path = "/wp-json/c3d-shipping/v1/bridge/dev-run-script/poll?machine_id=" +
                   Uri.EscapeDataString(_machineId ?? "");
        var (ok, status, body) = await SendAsync(HttpMethod.Get, path, null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new DevScriptsResult(), AuthorizationGateProblem(gate));
            return (null, status == HttpStatusCode.NotFound
                ? NotInstalledProblem(body, "dev-run-script")
                : $"dev-run-script poll answered {(int)status}");
        }
        try
        {
            var result = DevRunScript.ParseEnvelope(body);
            if (result.DeveloperMode is bool dev)
                NoteDeveloperMode(dev, "dev-run-script poll");
            return (result, null);
        }
        catch (Exception ex)
        {
            return (null, "dev-run-script poll reply could not be read: " + ex.Message);
        }
    }

    /// <summary>DEV RUN SCRIPT (§Z.6): claim one queued run —
    /// POST bridge/dev-run-script/claim {machine_id, run_id} ->
    /// {developer_mode, authorization_status, machine_id,
    /// run:{run_id, target_machine_id, script_language,
    /// script_text, script_sha256, timeout_seconds, destructive,
    /// destructive_reasons, approved, status, created_at,
    /// expires_at, claimed_at, claim_token}}.
    /// The claimed job carries the script text + token; null with
    /// a plain problem when the claim did not succeed (another
    /// bridge owns it, it expired, or the answer carried no
    /// script_text/claim_token) — the caller must not run
    /// anything then. Never outboxed: a stale claim is worse
    /// than a lost one.</summary>
    public async Task<(DevScriptJob? Job, string? Problem)> ClaimDevRunScriptAsync(
        DevScriptJob metadata, CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Post,
            "/wp-json/c3d-shipping/v1/bridge/dev-run-script/claim",
            new Dictionary<string, object?>
            {
                ["machine_id"] = _machineId ?? "",
                ["run_id"] = metadata.IdRaw,
            }, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (null, AuthorizationGateProblem(gate));
            return (null, status == HttpStatusCode.NotFound
                ? NotInstalledProblem(body, "dev-run-script")
                : $"dev-run-script claim answered {(int)status}");
        }
        try
        {
            var job = DevRunScript.ParseClaim(body, metadata);
            return job is null
                ? (null, "claim answer carried no script_text/claim_token")
                : (job, null);
        }
        catch (Exception ex)
        {
            return (null, "dev-run-script claim reply could not be read: " + ex.Message);
        }
    }

    /// <summary>DEV RUN SCRIPT (§Z.6): terminal result — POST
    /// bridge/dev-run-script/result {machine_id, run_id,
    /// claim_token, status, exit_code, stdout, stderr,
    /// started_at, finished_at, duration_ms, error_message}
    /// exactly; wire status completed/failed/timed_out/refused. A transport/5xx failure enters the offline
    /// outbox (the dashboard dedupes by run_id + claim_token);
    /// the poller also caches it for re-send on re-serve, and
    /// the script itself is never re-run either way.</summary>
    public async Task<bool> ReportDevRunScriptResultAsync(DevScriptReport report, CancellationToken ct)
    {
        var payload = report.ToPayload();
        var (sent, status, _) = await SendAsync(HttpMethod.Post,
            "/wp-json/c3d-shipping/v1/bridge/dev-run-script/result", payload, ct);
        if (!sent)
            MaybeOutbox("/wp-json/c3d-shipping/v1/bridge/dev-run-script/result", payload, status);
        return sent;
    }

    /// <summary>AGREEMENT (2026.1212.1803): Qwen's vote on a
    /// shared-log fix proposal — POST bridge/agent-fix-vote
    /// {entry_id, agent:"qwen", vote agree|disagree, reason}.</summary>
    public async Task<(bool Ok, string? Problem)> PostAgentFixVoteAsync(
        long entryId, string vote, string reason, CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Post,
            "/wp-json/c3d-shipping/v1/bridge/agent-fix-vote",
            new
            {
                entry_id = entryId,
                agent = "qwen",
                vote,
                reason,
            }, ct);
        return ok
            ? (true, null)
            : (false, status == HttpStatusCode.NotFound
                ? NotInstalledProblem(body, "agent fix-vote")
                : $"agent-fix-vote answered {(int)status}");
    }

    /// <summary>SHOP AI CHAT RELAY (2026.1210-ai-chat-bridge-relay,
    /// CONTRACT.md §Z.1): poll GET bridge/ai-chat-requests for
    /// the oldest unreported chat turn. Bearer <redacted> auth,
    /// same as the other bridge routes; a pending or revoked
    /// bridge gets no requests (the authorization gate
    /// normalizes to an empty list, like PollOcrJobsAsync). A
    /// 404 means the dashboard does not have the routes yet —
    /// the caller logs that once and stops polling until
    /// restart. Returns null on any failure (caller logs the
    /// reason).</summary>
    public async Task<(List<AiChatRequest>? Requests, string? Problem)> GetAiChatRequestsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get, "/wp-json/c3d-shipping/v1/bridge/ai-chat-requests", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<AiChatRequest>(), null);
            if (status == HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "AI chat"));
            if (status == HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"AI chat poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var requests = new List<AiChatRequest>();
            if (doc.RootElement.TryGetProperty("ai_chat_requests", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var row = JsonSerializer.Deserialize<AiChatRequest>(el.GetRawText(), JsonOptions);
                    if (row is not null) requests.Add(row);
                }
            }
            return (requests, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned an AI chat list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>BRIDGE HELPER SCRIPTS (2026.1116.0210,
    /// CONTRACT.md §T): fetch the dashboard-hosted canonical
    /// helper scripts — GET bridge/scripts. Follows the
    /// machine-config fetch pattern (same Bearer <redacted>, same
    /// 404/401 handling). Returns null on any failure; the caller
    /// logs the reason and keeps the local scripts. An empty
    /// list is a valid answer (no scripts published) — the
    /// caller treats it as "nothing to update", not an error.</summary>
    public async Task<(List<BridgeScript>? Scripts, string? Problem)> GetBridgeScriptsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get,
            "/wp-json/c3d-shipping/v1/bridge/scripts", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (null, AuthorizationGateProblem(gate));
            if (status == HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "bridge-scripts"));
            if (status == HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Bridge scripts fetch failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var scripts = new List<BridgeScript>();
            if (doc.RootElement.TryGetProperty("scripts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var script = JsonSerializer.Deserialize<BridgeScript>(el.GetRawText(), JsonOptions);
                    if (script is not null) scripts.Add(script);
                }
            }
            // SCRIPT VERSIONS (2026.1116.0211, contract
            // §T.3): the envelope carries the scripts'
            // version — a successful fetch applies that
            // version (see BridgeScriptsSync).
            ReadScriptsVersion(body);
            return (scripts, null);
        }
        catch (Exception ex)
        {
            return (null, $"Could not parse the dashboard bridge-scripts response: {ex.Message}");
        }
    }

    /// <summary>Fetch jobs the dashboard assigned to this bridge.
    /// Returns null when the dashboard could not be reached or the
    /// endpoints are not installed yet; the caller logs the reason.</summary>
    public async Task<(List<DashboardJob>? Jobs, string? Problem)> PollJobsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get,
            $"/wp-json/c3d-shipping/v1/bridge/jobs?bridge={Uri.EscapeDataString(_bridgeName)}", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<DashboardJob>(), null);
            if (status == HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "bridge"));
            if (status == HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard — it may be revoked or rotated. Re-copy the key from the dashboard settings (see SETUP.md).");
            return (null, $"Job poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var jobs = new List<DashboardJob>();
            if (doc.RootElement.TryGetProperty("jobs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var job = JsonSerializer.Deserialize<DashboardJob>(el.GetRawText(), JsonOptions);
                    if (job is not null) jobs.Add(job);
                }
            }
            return (jobs, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a job list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>Push one bed-view snapshot to the dashboard
    /// (farm/bed-snapshot). Returns (ok, status). A 404 means
    /// the dashboard plugin does not have the Bed View route
    /// yet — the caller logs that once and stops trying until
    /// restart, instead of spamming. The payload carries no
    /// credentials: printer name/ip/type, capture time, the
    /// JPEG bytes, the source label, and (2276) the feed
    /// type plus, for HTTP feeds only, a
    /// credential-stripped feed URL.</summary>
    public async Task<(bool Ok, System.Net.HttpStatusCode Status)> PushBedSnapshotAsync(CameraSnapshot snap, CancellationToken ct)
    {
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/bed-snapshot",
            new
            {
                printer_name = snap.PrinterName,
                printer_ip = snap.PrinterIp,
                printer_type = snap.PrinterType,
                captured_unix = snap.CapturedUnix,
                snapshot_base64 = snap.SnapshotBase64,
                snapshot_source = snap.SnapshotSource, bed_visual_state = snap.BedVisualState, bed_visual_confidence = snap.BedVisualConfidence, bed_visual_reason = snap.BedVisualReason, bed_visual_model = snap.BedVisualModel,
                feed_type = snap.FeedType,
                feed_url = snap.FeedUrl,
                camera_available = snap.CameraAvailable,
            }, ct);
        return (ok, status);
    }

    /// <summary>0.9.6: poll the dashboard for pending camera
    /// refresh requests (farm/camera-refresh, bridge-key
    /// auth). Returns IP (lower-cased) -> request unix time,
    /// or null on any failure (the caller then falls back to
    /// its normal once-a-minute snapshot cadence). No
    /// credentials, URLs, or snapshots are in this reply.</summary>
    public async Task<Dictionary<string, long>?> GetCameraRefreshRequestsAsync(CancellationToken ct)
    {
        var (ok, _, body) = await SendAsync(HttpMethod.Get, "/wp-json/c3d-shipping/v1/farm/camera-refresh", null, ct);
        if (!ok || string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("requests", out var reqs) || reqs.ValueKind != JsonValueKind.Object) return null;
            var out_ = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in reqs.EnumerateObject())
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var v))
                    out_[prop.Name.ToLowerInvariant()] = v;
            return out_;
        }
        catch { return null; }
    }

    /// <summary>Farm build, first stage: poll GET farm/jobs.
    /// Returns null on any failure (caller logs the reason).
    /// The dispatch field is the per-job command from the
    /// dashboard dispatch map, flattened into each job.</summary>
    public async Task<(List<FarmJob>? Jobs, string? Problem)> PollFarmJobsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get, "/wp-json/c3d-shipping/v1/farm/jobs?bridge=" + Uri.EscapeDataString(_bridgeName), null, ct); // 2026.1213.1922-nonowner-mac-job-filter owner identity
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<FarmJob>(), null);
            if (status == System.Net.HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "farm"));
            if (status == System.Net.HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Farm job poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var jobs = new List<FarmJob>();
            // 2026.1213.0344-dispatch-payload-evidence: ONE
            // malformed job must never kill the whole poll.
            // Previously any field type mismatch (e.g. a
            // string order_id/qty/plate) threw out of the
            // loop, PollFarmJobs returned null, and NO job
            // was acked while heartbeat stayed fresh. Parse
            // per job, log the raw dispatch evidence for a
            // skipped job, and keep the rest.
            var mapDispatch = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("dispatch", out var dmap) && dmap.ValueKind == JsonValueKind.Object)
                foreach (var prop in dmap.EnumerateObject())
                {
                    string cmd = "";
                    if (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String) cmd = c.GetString() ?? "";
                    else if (prop.Value.ValueKind == JsonValueKind.String) cmd = prop.Value.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(cmd)) mapDispatch[prop.Name] = cmd.Trim();
                }
            int skipped = 0;
            if (doc.RootElement.TryGetProperty("jobs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    try
                    {
                        var job = JsonSerializer.Deserialize<FarmJob>(el.GetRawText(), JsonOptions);
                        if (job is null) continue;
                        // Dispatch map is authoritative fallback:
                        // if per-job dispatch is blank but the
                        // map carries a command, use the map.
                        if (string.IsNullOrWhiteSpace(job.Dispatch) && mapDispatch.TryGetValue(job.JobId, out var mc))
                            job = job with { Dispatch = mc };
                        jobs.Add(job);
                    }
                    catch (Exception ex)
                    {
                        skipped++;
                        string Raw(string k) => el.ValueKind==JsonValueKind.Object && el.TryGetProperty(k,out var v) ? v.GetRawText() : "<absent>";
                        Program.Log($"[farm-payload] SKIPPED unparseable job job_id={Raw("job_id")} title={Raw("title")} status={Raw("status")} dispatch={Raw("dispatch")} printer={Raw("printer")} order_id={Raw("order_id")} qty={Raw("qty")} plate={Raw("plate")} ams_slot={Raw("ams_slot")}: {ex.Message}");
                    }
                }
            }
            // Evidence: what dispatch payload the bridge
            // actually sees, logged when the signature
            // changes (never every poll).
            var sig = string.Join(";", jobs.Where(j=>!string.IsNullOrWhiteSpace(j.Dispatch)||j.Status.Contains("pending",StringComparison.OrdinalIgnoreCase))
                .Select(j=>$"{j.JobId}|{j.Status}|{j.Dispatch}|{j.Printer}")) + $"#n={jobs.Count}#skip={skipped}#map={mapDispatch.Count}";
            if (!string.Equals(sig, _lastFarmPayloadSig, StringComparison.Ordinal))
            {
                _lastFarmPayloadSig = sig;
                Program.Log($"[farm-payload] jobs={jobs.Count} skipped={skipped} dispatch_map={mapDispatch.Count} pending_or_dispatched=[{sig}]");
            }
            return (jobs, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a farm job list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>Farm build: report a farm job outcome to POST
    /// farm/job-report. Status is started / paused / finished /
    /// failed / held, per the dashboard route. Started / failed
    /// are used only once a farm job actually starts or fails
    /// on a printer. Held is used when the bridge refuses a
    /// start dispatch (see FarmPoller.ReportHoldAsync): the
    /// dashboard shows "Held: &lt;reason&gt;" on the job and
    /// leaves it queued, so the bridge retries on its next
    /// poll once the problem is cleared.
    /// FARM REWRITE (2026.1117.2136, B3 follow-up): failed
    /// reports also carry the fault as STRUCTURED fields —
    /// hms_full_codes (full 16-digit HMS codes) + print_error
    /// (null when none reported) — so the dashboard can
    /// store and link them without parsing the reason text.
    /// The same detail still rides in 'reason' as the
    /// FaultSummary ("print_error=0x........; HMS ..."), which
    /// the dashboard extracts as a fallback. Both keys are
    /// null on non-failed reports. NEW BRIDGE FIELDS — now in
    /// bridge_sends for farm/job-report (contract); see the
    /// 2136 changes file.
    /// FLEET-HUB PARITY GAP G4 (2026.1202.1785): failed
    /// reports also carry hms_descriptions (parallel to
    /// hms_full_codes, same order) + print_error_description
    /// (null when no print_error) — the Bambu Wiki plain-
    /// language text for each fault code, so the dashboard
    /// can display the description without its own lookup.
    /// 2026.1202.0319-watchtower-phase2 (gaps #10, #25):
    /// filamentUsedGBasis names how filamentUsedG was
    /// measured ("moonraker_mm", CONTRACT.md §C.2; null =
    /// no measurement — Bambu always sends null here).
    /// finishedUnix is the Unix time the bridge observed the
    /// terminal state; null here means "stamp it now when
    /// the status is terminal (finished/failed), leave it
    /// null on any other status" — the observation and the
    /// send happen on the same poll tick, so send time IS
    /// observation time. The dashboard stores both beside
    /// its own receipt time for the latency audit.</summary>
    public async Task<bool> ReportFarmJobAsync(string jobId, string status, string reason, double? filamentUsedG, CancellationToken ct,
        IReadOnlyList<string>? hmsFullCodes = null, uint? printError = null, string? filamentUsedGBasis = null, long? finishedUnix = null,
        bool? printedFromCache = null, string? pauseSource = null) =>
        (await ReportFarmJobDeliveredAsync(jobId, status, reason, filamentUsedG, ct,
            hmsFullCodes, printError, filamentUsedGBasis, finishedUnix,
            printedFromCache, pauseSource)).Ok;

    /// <summary>PAUSE AUDIT (2026.1212.1649-pause-audit-
    /// fixes): the same farm job-report, but the caller
    /// learns whether a failed send was queued in the
    /// outbox (Outboxed — it will land) or lost outright
    /// (!Ok &amp;&amp; !Outboxed — a 4xx refusal or no
    /// outbox). The pause episode gate and the
    /// resume-at-printer 'started' report key their
    /// claim/clear decisions on exactly this: a claim
    /// stands only when the report landed or will land.</summary>
    public async Task<(bool Ok, bool Outboxed)> ReportFarmJobDeliveredAsync(string jobId, string status, string reason, double? filamentUsedG, CancellationToken ct,
        IReadOnlyList<string>? hmsFullCodes = null, uint? printError = null, string? filamentUsedGBasis = null, long? finishedUnix = null,
        bool? printedFromCache = null, string? pauseSource = null)
    {
        var terminalUnix = finishedUnix ?? ((status is "finished" or "failed")
            ? DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            : (long?)null);
        // 2026.1202.1785-fleet-hub-parity (G1): whether the
        // start skipped the upload because the file was
        // already in the printer's cache. Sent only with
        // "started" (null otherwise); the dashboard does
        // not read it yet.
        var payload = new { job_id = jobId, status, reason, filament_used_g = filamentUsedG, filament_used_g_basis = filamentUsedGBasis, finished_unix = terminalUnix, hms_full_codes = hmsFullCodes, print_error = FormatPrintError(printError),
                // FLEET-HUB PARITY GAP G4 (2026.1202.1785):
                // plain-language descriptions for the fault
                // fields above, from the Bambu Lab Wiki
                // (ErrorDescriptions) — hms_descriptions is
                // parallel to hms_full_codes (same order).
                // Both are null on non-failed reports, like
                // the code fields themselves.
                hms_descriptions = hmsFullCodes is { Count: > 0 } ? ErrorDescriptions.DescribeHmsFullCodes(hmsFullCodes) : null,
                print_error_description = ErrorDescriptions.DescribePrintErrorOrNull(printError), printed_from_cache = printedFromCache,
                // PAUSE SOURCE (2026.1212.1639-pause-source,
                // CONTRACT.md §C): which path paused the
                // print — dashboard_control / tray /
                // temperature_watch / failure_detection /
                // printer_initiated / runout. Sent only
                // with "paused" (null otherwise); an
                // invalid value is never sent.
                pause_source = status == "paused" && PauseSource.IsValid(pauseSource) ? pauseSource : null };
        var (ok, sendStatus, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/job-report?bridge=" + Uri.EscapeDataString(_bridgeName), payload, ct);
        // OFFLINE-FIRST QUEUE (V2a, §F.27): a report the
        // dashboard never received is queued, not lost —
        // the outbox flushes it when the site returns.
        var outboxed = !ok && MaybeOutbox("/wp-json/c3d-shipping/v1/farm/job-report?bridge=" + Uri.EscapeDataString(_bridgeName), payload, sendStatus);
        return (ok, outboxed);
    }

    /// <summary>FARM REWRITE (2026.1117.2136, B3 follow-up):
    /// print_error goes on the wire ONLY as a hex string with
    /// a 0x prefix, e.g. "0x0502402D" — the dashboard's
    /// parse_fault_print_error (0213, D4) refuses a bare
    /// decimal ("the base must never be guessed"), so a JSON
    /// number would be silently dropped from the structured
    /// fields (and the reason fallback would not run when
    /// hms_full_codes parsed fine). The uint is therefore
    /// formatted here at the send boundary. Null when no
    /// fault was reported.</summary>
    public static string? FormatPrintError(uint? printError) =>
        printError is uint v ? "0x" + v.ToString("X8") : null;

    /// <summary>AMS SAFETY REPORT (2026.1109): report one AMS
    /// verdict for a queued farm job to POST farm/safety-report.
    /// The dashboard sets the job's ams_confirmed flag from
    /// ams_match, which is what lets Start enable without a
    /// manual AMS confirmation. Only ams_match is ever sent
    /// here — bed_vacant is NEVER reported by this bridge: the
    /// bridge cannot see the bed (no vision analysis, by
    /// design — see Safety.cs), so it never claims a bed is
    /// empty. Returns (ok, status): a 404 means the dashboard
    /// plugin does not have the safety-report route yet, and
    /// the caller stops reporting until restart instead of
    /// spamming it, exactly like the bed-snapshot rule.</summary>
    public async Task<(bool Ok, System.Net.HttpStatusCode Status)> ReportSafetyAsync(string jobId, bool amsMatch, CancellationToken ct)
    {
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/safety-report?bridge=" + Uri.EscapeDataString(_bridgeName),
            new { job_id = jobId, ams_match = amsMatch }, ct);
        return (ok, status);
    }

    /// <summary>BRIDGE-READS BUILD: report a streaming G-code
    /// parse for a farm job to the dashboard's farm/job-report
    /// route with status "file_parsed". The dashboard stores
    /// the declaration on the job record WITHOUT changing the
    /// job's status or clearing its dispatch (see the
    /// dashboard's file_parsed branch). A failed report is
    /// informational only: the caller must NOT hold or fail
    /// the job for it, and an older dashboard that rejects
    /// the unknown status simply never stores the parse.
    /// 2026.1119.0710-resume-filament: the file totals ride
    /// the same report (CONTRACT.md §C.1) — grams from the
    /// declaration's TotalGrams (header or E-sum), minutes
    /// from TotalMinutes (header only). Totals are slicer
    /// estimates, never measured use: they are never sent
    /// as filament_used_g. Null totals are sent as null;
    /// the dashboard stores only a positive figure.</summary>
    /// <summary>2026.1204.1798-aux-reach (CONTRACT.md §C.1):
    /// the plate geometry rides the same file_parsed report
    /// — the union extrusion extents in mm (plateMin/Max
    /// X/Y, plateMaxZ), the logical nozzle per project
    /// filament position (plateNozzleMap, comma-joined "1,2"),
    /// and the used filament positions (plateUsedFilamentIds,
    /// comma-joined, as recorded). Null = undeterminable:
    /// the dashboard stores only what the report carries
    /// and never blanks values already stored. A plain
    /// G-code file carries extents + used ids but no nozzle
    /// map (no config maps to read it from) — the dashboard
    /// gate fails closed on the missing datum, never on a
    /// guess.</summary>
    /// <summary>Report a parsed file to the dashboard
    /// (file_parsed). QUEUE-CLEARING (2026.1206.1803,
    /// item 1b): the report now carries the filament list
    /// AS THE BRIDGE READS IT — `file_filaments`, one
    /// "Material #HEX" entry per position in file order
    /// (e.g. "PETG #FFFFFF, PETG #000000"), plus
    /// `file_filaments_source` naming the source — so the
    /// dashboard can flag a file-vs-bridge disagreement on
    /// the job instead of each side trusting its own read.
    /// SOURCE OF TRUTH (verified from source, Dec 6): the
    /// bridge NEVER reads basematerials, and reads
    /// project_settings.config ONLY for filament_map /
    /// physical_extruder_map (nozzle mapping). The filament
    /// types the bridge sends with come from the G-code
    /// header's filament_type / filament_colour lines
    /// (GcodeDeclaration.FilamentTypes/FilamentColours) —
    /// for a plate, Metadata/plate_1.gcode's header, which
    /// the slicer wrote from the slice presets. The
    /// alphabet job's PLA-vs-PETG disagreement is exactly
    /// this: the library file's basematerials say PETG
    /// White/Black while its project_settings says PLA/PLA
    /// (the Dec 3 fix updated basematerials but never
    /// project_settings) — the dashboard reads
    /// project_settings (PLA), the bridge reads the plate
    /// header the slicer wrote from PETG presets (PETG).
    /// Neither side is "wrong" about its own read; the
    /// file is internally inconsistent, and the repair
    /// (Route A) rewrites all three places consistently.
    /// The dashboard half (read file_filaments, compare
    /// with the library file's project_settings, flag the
    /// disagreement) is the coordinator's 0373 side; the
    /// contract entry for the two new keys is the parent's
    /// to add. An empty filament list sends "" (no
    /// filaments declared), never omitted.</summary>
    public async Task<bool> ReportFileParseAsync(string jobId, GcodeDeclaration decl, CancellationToken ct,
        double? fileTotalG = null, string? fileTotalGBasis = null, double? fileTotalMinutes = null, string? fileTotalMinutesBasis = null,
        double? plateMinX = null, double? plateMaxX = null, double? plateMinY = null, double? plateMaxY = null, double? plateMaxZ = null,
        string? plateNozzleMap = null, string? plateUsedFilamentIds = null)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/job-report?bridge=" + Uri.EscapeDataString(_bridgeName),
            new
            {
                job_id = jobId,
                status = "file_parsed",
                declared_tool = decl.FirstTool,
                tool_sequence = string.Join(",", decl.ToolsInOrder),
                file_profile = decl.Profile,
                file_nozzle_mm = decl.SlicedNozzleMm,
                slicer = decl.Slicer,
                layers = decl.Layers,
                file_total_g = fileTotalG,
                file_total_g_basis = fileTotalGBasis,
                file_total_minutes = fileTotalMinutes,
                file_total_minutes_basis = fileTotalMinutesBasis,
                plate_min_x_mm = plateMinX,
                plate_max_x_mm = plateMaxX,
                plate_min_y_mm = plateMinY,
                plate_max_y_mm = plateMaxY,
                plate_max_z_mm = plateMaxZ,
                plate_nozzle_map = plateNozzleMap,
                plate_used_filament_ids = plateUsedFilamentIds,
                file_filaments = FormatFileFilaments(decl),
                file_filaments_source = "G-code header filament_type/filament_colour, in file order",
            }, ct);
        return ok;
    }

    /// <summary>QUEUE-CLEARING (2026.1206.1803, item 1b): the
    /// file_parsed `file_filaments` value — one "Material
    /// #HEX" entry per declared filament, in file order,
    /// comma-separated ("" when the file declares none). A
    /// missing colour reads as the bare material; a missing
    /// material as the bare colour; both missing as "".
    /// Internal static so the harness pins the exact wire
    /// shape the dashboard compares against the library
    /// file's project_settings.</summary>
    internal static string FormatFileFilaments(GcodeDeclaration decl)
    {
        var filamentCount = Math.Max(decl.FilamentTypes.Count, decl.FilamentColours.Count);
        var filamentEntries = new List<string>();
        for (var i = 0; i < filamentCount; i++)
        {
            var material = i < decl.FilamentTypes.Count ? decl.FilamentTypes[i].Trim() : "";
            var colour = i < decl.FilamentColours.Count ? decl.FilamentColours[i].Trim() : "";
            var entry = (material + (colour.Length > 0 ? " #" + colour.TrimStart('#') : "")).Trim();
            filamentEntries.Add(entry);
        }
        return string.Join(", ", filamentEntries);
    }

    /// <summary>AUTO-START BUILD: report a farm job control
    /// outcome that needs its command named — the dashboard's
    /// control_failed branch requires it (a pause/stop/fail
    /// command that the bridge could not execute keeps the
    /// dispatch pending so the bridge retries on its next
    /// poll, instead of silently dropping the operator's
    /// pause/stop). Status is "control_failed" here; the
    /// command is "pause", "stop", or "fail".</summary>
    public async Task<bool> ReportFarmControlAsync(string jobId, string status, string reason, string command, CancellationToken ct)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/job-report?bridge=" + Uri.EscapeDataString(_bridgeName),
            new { job_id = jobId, status, reason, command }, ct);
        return ok;
    }

    /// <summary>AUTO-START BUILD: poll GET farm/slice-jobs for
    /// pending in-dashboard slice requests. Returns null on
    /// any failure (caller logs the reason). MULTI-BRIDGE
    /// (2026.1108): a bridge with a machine_id asks with
    /// ?machine_id=&lt;id&gt; and the dashboard serves only the
    /// pending jobs assigned to that machine; a legacy bridge
    /// (no machine_id) gets only unassigned jobs — exactly
    /// today's behavior — so a job another machine already
    /// owns is never served twice.</summary>
    public async Task<(List<SliceJob>? Jobs, string? Problem)> PollSliceJobsAsync(CancellationToken ct)
    {
        var url = "/wp-json/c3d-shipping/v1/farm/slice-jobs"
            + (_machineId is null ? "" : "?machine_id=" + Uri.EscapeDataString(_machineId));
        var (ok, status, body) = await SendAsync(HttpMethod.Get, url, null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<SliceJob>(), null);
            if (status == System.Net.HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "slice"));
            if (status == System.Net.HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Slice job poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var jobs = new List<SliceJob>();
            if (doc.RootElement.TryGetProperty("jobs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var job = JsonSerializer.Deserialize<SliceJob>(el.GetRawText(), JsonOptions);
                    if (job is not null) jobs.Add(job);
                }
            }
            return (jobs, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a slice job list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>AUTO-START BUILD: report a slice outcome to
    /// POST farm/slice-report. Status is "done" (gcode_base64
    /// + file_name + sliced_for carried) or "failed" (reason
    /// carried, no file). The dashboard saves a done file
    /// as the library entry's sliced attachment; a failed
    /// slice never attaches anything. MULTI-BRIDGE
    /// (2026.1108): status "started" is the claim — the
    /// bridge reports it the moment a slice starts, the
    /// dashboard marks the job 'slicing' with claimed_at,
    /// and the first claim wins, so two bridges never slice
    /// the same job. Every report carries this bridge's
    /// machine_id when configured; in legacy mode none is
    /// sent and the job keeps its assignment (or stays
    /// unassigned, as today). SLICE REPORT TIMEOUT
    /// (2026.1116.1538): the report rides the 10-minute
    /// client — a "done" report carries the whole G-code
    /// file base64-encoded, and the 30 s client timed out
    /// on every large report. Returns (ok, reason, status
    /// code): the failure detail (HTTP status + body, or
    /// "Request timed out.") on a failed report, so the caller
    /// can log WHY it failed instead of only that it failed —
    /// the old bool-only return hid the error by design. The
    /// status code is the dashboard's HTTP status (0 = the
    /// request never reached the dashboard: timeout or
    /// unreachable). MULTI-COPY SLICE (2026.1204.1796): the
    /// caller uses it to tell a 4xx dashboard REFUSAL (the
    /// report is too large, the job is unknown — retrying
    /// will never help, so the job fails honestly) from a
    /// transport failure (retrying may help, so the job stays
    /// pending).</summary>
    public async Task<(bool Ok, string Reason, int StatusCode)> ReportSliceAsync(string sliceJobId, string status, string reason,
        string? gcodeBase64, string? fileName, string? slicedFor, CancellationToken ct, string? plateBase64 = null,
        string? thumbnailPngBase64 = null, List<Dictionary<string, object?>>? gramPlan = null,
        string? declaredTool = null, string? declaredFilamentMaterial = null,
        string? declaredFilamentColor = null, string? plateType = null,
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B1):
        // named failure fields (contract §E.2) — sent only
        // when set, so started/done reports are unchanged.
        string? errorCode = null, int? exitCode = null, string? slicer = null, string? resultMessage = null, string? slicedBuildPlateType = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["slice_job_id"] = sliceJobId,
            ["status"] = status,
            ["reason"] = reason,
            ["gcode_base64"] = gcodeBase64,
            ["file_name"] = fileName,
            ["sliced_for"] = slicedFor,
            // BAMBU PLATE REMAP (2026.1129.1778-remap-before-
            // verify, contract §E.2): the slice declares what
            // it is, so the dashboard never has to guess from
            // the bytes — declared_tool is the parsed G-code's
            // first tool ("T0"/"T1", "" when the slice
            // declares no tool, same name/shape as the
            // file_parsed report's declared_tool);
            // declared_filament_material / declared_filament_
            // color are the used filament's material and color
            // (color is the bare upper-case hex, no '#', the
            // same form as the gram plan's color — "" when
            // unknown); plate_type is "plate" for a real
            // .gcode.3mf plate and "gcode" for plain G-code.
            // Null on started/failed reports (no file yet).
            // The dashboard 0310 side reads these four keys;
            // an older dashboard ignores unknown keys.
            ["declared_tool"] = declaredTool,
            ["declared_filament_material"] = declaredFilamentMaterial,
            ["declared_filament_color"] = declaredFilamentColor,
            ["plate_type"] = plateType,
            // FARM REWRITE (2026.1117.2136, B4 + dashboard D1):
            // a Bambu Studio slice reports the real .gcode.3mf
            // plate here (base64) with a file_name ending
            // .gcode.3mf, and gcode_base64 stays null. The
            // dashboard 0213 slice-report endpoint reads
            // plate_base64 (D1); the 0212 endpoint does not —
            // a plate report to 0212 is refused and the slice
            // job stays pending (safe, retried). NEW BRIDGE
            // FIELD — needs a contract entry (dashboard side);
            // see the 2136 changes file.
            ["plate_base64"] = plateBase64,
            // BRIDGE SLICE SERVICE (2026.1128.1774, contract
            // §E.2): the rendered model thumbnail (PNG,
            // base64; the largest profile spec, capped at 1
            // MB — over the cap it is sent as null) and the
            // per-slot gram plan ({slot, tool, grams,
            // material, color}) parsed from the sliced
            // G-code footer. The dashboard merge that reads
            // them lands in a later dashboard build; until
            // then the contract check is expected to fail on
            // exactly these two keys.
            ["thumbnail_png_base64"] = thumbnailPngBase64 is not null && thumbnailPngBase64.Length <= 1024 * 1024
                ? thumbnailPngBase64 : null,
            ["gram_plan"] = gramPlan,
            // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B1
            // + contract §E.2): failed slice reports may carry
            // the named error code, the slicer process exit
            // code, the slicer name, and the slicer's
            // result.json message verbatim.
            ["error_code"] = errorCode,
            ["exit_code"] = exitCode,
            ["slicer"] = slicer,
            ["result_message"] = resultMessage,
            ["sliced_build_plate_type"] = slicedBuildPlateType,
        };
        if (_machineId is not null) payload["machine_id"] = _machineId;
        var (ok, code, body) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/slice-report", payload, ct, longTimeout: true);
        return ok ? (true, "", (int)code) : (false, $"Slice report answered {(int)code}: {Trim(body)}", (int)code);
    }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B5 + contract §E.2a): one chunk of a chunked slice
    /// report — POST /farm/slice-chunk on the 10-minute
    /// client. The payload carries slice_job_id, chunk_index
    /// (0-based), chunk_total, chunk_base64, file_name,
    /// sliced_for, reason, machine_id, upload_id (fresh nonce
    /// per upload attempt), sha256 (whole file), total_bytes
    /// (whole file, decoded bytes); the final chunk
    /// additionally carries the §E.2 extras. Returns (Ok,
    /// Reason, StatusCode, Received, MissingIndex): Received
    /// is the acked index ({ok, received: index}); MissingIndex
    /// is the piece the dashboard reports missing at finish.
    /// A 404 means the dashboard has no slice-chunk endpoint
    /// (old dashboard) — the caller falls back to single-shot
    /// for files ≤ 64 MiB and fails honestly above it.</summary>
    public async Task<(bool Ok, string Reason, int StatusCode, int? Received, int? MissingIndex)> ReportSliceChunkAsync(
        Dictionary<string, object?> chunkPayload, CancellationToken ct)
    {
        if (_machineId is not null) chunkPayload["machine_id"] = _machineId;
        var (ok, code, body) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/slice-chunk", chunkPayload, ct, longTimeout: true);
        int? received = null;
        int? missing = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("received", out var r) && r.ValueKind == JsonValueKind.Number) received = r.GetInt32();
            foreach (var key in new[] { "missing", "missing_index", "missingIndex" })
                if (doc.RootElement.TryGetProperty(key, out var m) && m.ValueKind == JsonValueKind.Number) missing = m.GetInt32();
        }
        catch { /* a non-JSON body carries no ack */ }
        return ok ? (true, "", (int)code, received, missing)
            : (false, $"Slice chunk answered {(int)code}: {Trim(body)}", (int)code, received, missing);
    }

    /// <summary>THERMAL LABEL PRINTING (2026.1114.2145,
    /// CONTRACT.md §S.1): poll GET farm/print-jobs for
    /// pending thermal print jobs. Same Bearer key as every
    /// other dashboard request. A bridge with a machine_id
    /// asks with ?machine_id=&lt;id&gt; and the dashboard
    /// serves only the pending jobs assigned to that machine;
    /// a legacy bridge (no machine_id) is served nothing —
    /// anonymous callers get no jobs, by design. Returns null
    /// on any failure (caller logs the reason). A 404 means
    /// the thermal endpoints are not installed yet.</summary>
    public async Task<(List<PrintJob>? Jobs, string? Problem)> PollPrintJobsAsync(CancellationToken ct)
    {
        var url = "/wp-json/c3d-shipping/v1/farm/print-jobs"
            + (_machineId is null ? "" : "?machine_id=" + Uri.EscapeDataString(_machineId));
        var (ok, status, body) = await SendAsync(HttpMethod.Get, url, null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<PrintJob>(), null);
            if (status == System.Net.HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "thermal print"));
            if (status == System.Net.HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Print job poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var jobs = new List<PrintJob>();
            if (doc.RootElement.TryGetProperty("jobs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var job = JsonSerializer.Deserialize<PrintJob>(el.GetRawText(), JsonOptions);
                    if (job is not null) jobs.Add(job);
                }
            }
            return (jobs, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a print job list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>THERMAL LABEL PRINTING (2026.1114.2145,
    /// CONTRACT.md §S.3): report a print outcome to POST
    /// farm/print-report. Status is "started" (the claim —
    /// first claim wins, reported the moment the bridge
    /// takes the job), "done" (the label physically
    /// printed), or "failed" (reason carried, and the
    /// caller ALSO reports thermal_print_failed via the
    /// error-report funnel). Every report carries this
    /// bridge's machine_id when configured; in legacy mode
    /// none is sent. NOTE for the contract checker: this
    /// method contains ONLY the payload Dictionary — no
    /// other `new {` anywhere in it, or its keys would be
    /// mistaken for sent keys and fail the check.</summary>
    public async Task<bool> ReportPrintAsync(string printJobId, string status, string reason, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["print_job_id"] = printJobId,
            ["status"] = status,
            ["reason"] = reason,
        };
        if (_machineId is not null) payload["machine_id"] = _machineId;
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/print-report", payload, ct);
        return ok;
    }

    /// <summary>BLENDER MESH TOOL (2026.1109.0163): poll GET
    /// farm/blender-jobs for pending Blender mesh jobs.
    /// Same Bearer key as every other dashboard request.
    /// Returns null on any failure (caller logs the
    /// reason). A 404 means the Blender endpoints are not
    /// installed yet — logged once by the caller, like the
    /// OCR endpoint rule.</summary>
    public async Task<(List<BlenderJob>? Jobs, string? Problem)> PollBlenderJobsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get, "/wp-json/c3d-shipping/v1/farm/blender-jobs", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<BlenderJob>(), null);
            if (status == System.Net.HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "Blender"));
            if (status == System.Net.HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Blender job poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var jobs = new List<BlenderJob>();
            if (doc.RootElement.TryGetProperty("jobs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var job = JsonSerializer.Deserialize<BlenderJob>(el.GetRawText(), JsonOptions);
                    if (job is not null) jobs.Add(job);
                }
            }
            return (jobs, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a Blender job list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>BLENDER MESH TOOL (2026.1109.0163): report a
    /// Blender outcome to POST farm/blender-report. Status is
    /// "done" (result carried — a check result, or
    /// { before, after } plus fixed_base64 + fixed_file_name
    /// for a fix) or "failed" (reason carried, no file).
    /// The dashboard stores a done check result on the
    /// library entry, and saves a done fix as a NEW library
    /// entry; a failed Blender job never attaches anything.
    /// Status "started" is the claim — the bridge reports it
    /// the moment the first Blender run starts, the dashboard
    /// marks the job 'running' with claimed_at, and the first
    /// claim wins, so two bridges never run the same job.
    /// Every report carries this bridge's machine_id when
    /// configured; in legacy mode none is sent. The result is
    /// a JsonElement parsed from the script's MESH_JSON line
    /// (never built from literal keys here, so the contract
    /// checker sees only the top-level wire fields).</summary>
    public async Task<bool> ReportBlenderAsync(string blenderJobId, string status, string reason,
        JsonElement? result, string? fixedBase64, string? fixedFileName, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["blender_job_id"] = blenderJobId,
            ["status"] = status,
            ["reason"] = reason,
            ["result"] = result,
            ["fixed_base64"] = fixedBase64,
            ["fixed_file_name"] = fixedFileName,
        };
        if (_machineId is not null) payload["machine_id"] = _machineId;
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/blender-report", payload, ct);
        return ok;
    }

    /// <summary>LITHOPHANE (2026.1107): poll GET
    /// c3d-lithophane/v1/generation-jobs for pending
    /// print-file generation jobs. Same Bearer key as every
    /// other dashboard request. Returns null on any failure
    /// (caller logs the reason). A 404 means the lithophane
    /// plugin routes are not installed yet — logged once by
    /// the caller, like the OCR endpoint rule.</summary>
    public async Task<(List<LithophaneJob>? Jobs, string? Problem)> PollLithophaneJobsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get, "/wp-json/c3d-lithophane/v1/generation-jobs", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<LithophaneJob>(), null);
            if (status == System.Net.HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "lithophane generation"));
            if (status == System.Net.HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Lithophane job poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var jobs = new List<LithophaneJob>();
            if (doc.RootElement.TryGetProperty("jobs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var job = JsonSerializer.Deserialize<LithophaneJob>(el.GetRawText(), JsonOptions);
                    if (job is not null) jobs.Add(job);
                }
            }
            return (jobs, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a lithophane job list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>LITHOPHANE (2026.1107): report a generation
    /// outcome to POST c3d-lithophane/v1/generation-report.
    /// Status is "done" (model 3MF + sliced G-code names,
    /// sizes and layer count carried — the files themselves
    /// already sit in the Drive order folder, so nothing is
    /// base64'd back) or "failed" (reason carried, no
    /// files). The dashboard verifies the files are actually
    /// in Drive before marking the job done.</summary>
    public async Task<bool> ReportLithophaneAsync(string jobId, string status, string reason,
        string? model3mfName, string? gcodeName, string? plate3mfName,
        long modelBytes, long gcodeBytes, int layers, CancellationToken ct)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-lithophane/v1/generation-report",
            new
            {
                job_id = jobId,
                status,
                reason,
                model_3mf_name = model3mfName,
                gcode_name = gcodeName,
                plate_3mf_name = plate3mfName,
                model_bytes = modelBytes,
                gcode_bytes = gcodeBytes,
                layers,
            }, ct);
        return ok;
    }

    /// <summary>AUTO-START BUILD: report a detected printer
    /// move to POST farm/printer-moved. The dashboard
    /// updates its manual printer record for that name to
    /// the new IP and posts a Farm tab notice. A move is
    /// reported only when the bridge matched the printer by
    /// serial (Bambu) or learned Moonraker hostname
    /// (Snapmaker) — never by "an open port looks close".
    /// 2026.1030.1511-farm-dedupe: the report also carries
    /// the serial identity key, so the dashboard matches by
    /// serial first, then name, then old IP.</summary>
    public async Task<bool> ReportPrinterMovedAsync(string name, string type,
        string oldIp, string newIp, string matchEvidence, string serial, CancellationToken ct)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/printer-moved",
            new
            {
                printer_name = name,
                printer_type = type,
                old_ip = oldIp,
                new_ip = newIp,
                evidence = matchEvidence,
                serial,
            }, ct);
        return ok;
    }

    /// <summary>NETWORK DISCOVERY (2026.1207.1648, contract
    /// §F.18): report one scan's findings to POST
    /// farm/printer-discovery. The dashboard upserts
    /// discovered printers by serial and never creates a
    /// second record for a known serial. Only printers NOT
    /// in the local config are in `discovered`; known moves
    /// travel the §F.2 printer-moved path instead. The
    /// dashboard handler does not exist yet (this build
    /// proposes the names); a 404 is a plain false, never
    /// an exception — the bridge keeps the findings for the
    /// next scan.</summary>
    public async Task<bool> ReportPrinterDiscoveryAsync(DiscoveryScanResult result, CancellationToken ct)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/printer-discovery",
            new
            {
                scan_id = result.ScanId,
                trigger = result.Trigger,
                started_unix = result.Started.ToUnixTimeSeconds(),
                finished_unix = result.Finished.ToUnixTimeSeconds(),
                discovered = result.Discovered.Select(d => new
                {
                    serial = d.Serial,
                    printer_type = d.PrinterType,
                    ip = d.Ip,
                    model = d.Model ?? "",
                    name = d.Name ?? "",
                    firmware = d.Firmware ?? "",
                    evidence = d.Evidence,
                    verdict = d.Verdict,
                }),
                known_seen = result.KnownSeen,
                subnets = result.Subnets,
            }, ct);
        return ok;
    }

    /// <summary>OFFLINE ALERTS (2026.1207.1648, contract
    /// §F.19/§F.26): report one alert event to POST
    /// farm/printer-alert. Event is "offline" (silent 10
    /// min), "back_online" (reconnected), or "bed_occupied"
    /// (finished print still on the bed after 30 min).
    /// Proposed names — the dashboard handler does not
    /// exist yet; a 404 is a plain false.</summary>
    public async Task<bool> ReportPrinterAlertAsync(PrinterAlert alert, CancellationToken ct)
    {
        var payload = new
        {
            serial = alert.Serial,
            printer_name = alert.PrinterName,
            printer_type = alert.PrinterType,
            @event = alert.Event,
            last_seen_unix = alert.LastSeenUnix,
            silence_minutes = alert.SilenceMinutes,
            job_id = alert.JobId ?? "",
        };
        var (ok, sendStatus, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/printer-alert", payload, ct);
        // OFFLINE-FIRST QUEUE (V2a, §F.27): an alert the
        // dashboard never received is queued, not lost.
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/printer-alert", payload, sendStatus);
        return ok;
    }

    /// <summary>DAILY FARM SUMMARY (2026.1207.1648, contract
    /// §F.24): report yesterday's summary to POST
    /// farm/daily-summary. Numbers only from what the bridge
    /// recorded. Proposed names — the dashboard handler does
    /// not exist yet; a 404 is a plain false.</summary>
    public async Task<bool> ReportDailySummaryAsync(Dictionary<string, object?> report, CancellationToken ct)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/daily-summary",
            report, ct);
        return ok;
    }

    /// <summary>SHIP-BY WARNING (Bridge V2a, contract
    /// §F.31): report that a queued job cannot finish by
    /// its ship-by date, with the earliest it could
    /// finish. Proposed names — the dashboard handler
    /// does not exist yet; a 404 is a plain false. A
    /// warning only: it never holds, pauses, or reorders
    /// a job.</summary>
    public async Task<bool> ReportShipByWarningAsync(ShipByVerdict verdict, string printer, CancellationToken ct)
    {
        var payload = new
        {
            job_id = verdict.JobId,
            printer,
            ship_by = verdict.ShipByRaw ?? "",
            ship_by_unix = verdict.ShipByUtc is null ? (long?)null : new DateTimeOffset(verdict.ShipByUtc.Value).ToUnixTimeSeconds(),
            earliest_finish_unix = verdict.EarliestFinishUtc is null ? (long?)null : new DateTimeOffset(verdict.EarliestFinishUtc.Value).ToUnixTimeSeconds(),
            queue_ahead_minutes = verdict.QueueAheadMinutes,
            reason = verdict.Reason,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/ship-by-warning", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/ship-by-warning", payload, status);
        return ok;
    }

    /// <summary>RUNOUT SWITCH (Bridge V2a, contract §F.29):
    /// report a mid-print filament runout and what the
    /// bridge did about it: "resume" (a genuine same
    /// material + colour match on another tray — the
    /// print resumed) or "hold" (no match — the print
    /// stays paused). Proposed names — the dashboard
    /// handler does not exist yet; a 404 is a plain false.</summary>
    public async Task<bool> ReportRunoutSwitchAsync(string jobId, string printer, string action,
        string? fromSlot, string? toSlot, string reason, CancellationToken ct)
    {
        var payload = new
        {
            job_id = jobId,
            printer,
            action,
            from_slot = fromSlot ?? "",
            to_slot = toSlot ?? "",
            reason,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/runout-switch", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/runout-switch", payload, status);
        return ok;
    }

    /// <summary>BATCH MODE (Bridge V2a, contract §F.33):
    /// ask the dashboard to create the child jobs for a
    /// batch plan (one copy per eligible printer). The
    /// dashboard answers { ok, children: [{ copy_index,
    /// job_id }] } when the endpoint exists; a 404 (or
    /// any failure) returns an empty map and the bridge
    /// falls back to a single multi-copy plate. Proposed
    /// names — the dashboard handler does not exist yet.</summary>
    public async Task<(bool Ok, HttpStatusCode Status, Dictionary<int, string> ChildJobIds)> ReportBatchPlanAsync(
        string parentJobId, IReadOnlyList<BatchCopyAssignment> copies, CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/batch-plan",
            new
            {
                parent_job_id = parentJobId,
                copies = copies.Select(c => new
                {
                    copy_index = c.CopyIndex,
                    printer = c.Printer,
                    printer_ip = c.PrinterIp,
                }),
            }, ct);
        var children = new Dictionary<int, string>();
        if (ok)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("children", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (el.TryGetProperty("copy_index", out var idx) && idx.ValueKind == JsonValueKind.Number
                            && el.TryGetProperty("job_id", out var jid) && jid.ValueKind == JsonValueKind.String)
                        {
                            var id = jid.GetString();
                            if (!string.IsNullOrWhiteSpace(id)) children[idx.GetInt32()] = id;
                        }
                    }
                }
            }
            catch { /* a body without children is an empty map, never a crash */ }
        }
        return (ok, status, children);
    }

    /// <summary>FAILOVER FOR COPIES (Bridge V2a, contract
    /// §F.34): report that an unfinished batch copy moved
    /// from a dead printer to a replacement. Proposed
    /// names — the dashboard handler does not exist yet;
    /// a 404 is a plain false. The copy's own
    /// "interrupted" job-report carries the same move, so
    /// the record exists even before the dashboard builds
    /// this endpoint.</summary>
    public async Task<bool> ReportBatchFailoverAsync(CopyFailoverDecision decision, string parentJobId, CancellationToken ct)
    {
        var payload = new
        {
            parent_job_id = parentJobId,
            copy_index = decision.CopyIndex,
            job_id = decision.JobId,
            from_printer = decision.FromPrinter,
            to_printer = decision.ToPrinter,
            reason = decision.Reason,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/batch-failover", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/batch-failover", payload, status);
        return ok;
    }

    /// <summary>DISK WATCH (Bridge V2a, contract §F.35):
    /// report the shop PC drive state and what the
    /// auto-clean deleted (oldest-first, never a live or
    /// queued job's files). Proposed names — the
    /// dashboard handler does not exist yet; a 404 is a
    /// plain false. The same state also rides every
    /// status push (disk_free_bytes / disk_total_bytes /
    /// disk_state), so the dashboard sees it even before
    /// this endpoint exists.</summary>
    public async Task<bool> ReportDiskWatchAsync(DiskSnapshot snapshot, IReadOnlyList<string> cleanedFiles, CancellationToken ct)
    {
        var payload = new
        {
            drive = snapshot.Drive,
            total_bytes = snapshot.TotalBytes,
            free_bytes = snapshot.FreeBytes,
            state = snapshot.State,
            reason = snapshot.Reason,
            cleaned_files = cleanedFiles,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/disk-watch", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/disk-watch", payload, status);
        return ok;
    }

    /// <summary>BRIDGE V2b (2026.1207, contract §F.37):
    /// first-layer inspection report for one job. The result is
    /// ALWAYS "not_reported" — the printer reports no pass/fail
    /// field; the report carries the capability (lidar or not),
    /// whether inspection was enabled at send, and whether the
    /// inspection HMS code was observed (and when). A report the
    /// dashboard never receives is queued, not lost.</summary>
    public async Task<bool> ReportFirstLayerAsync(FirstLayerReport report, string printer, CancellationToken ct)
    {
        var payload = new
        {
            job_id = report.JobId,
            printer,
            has_lidar = report.HasLidar,
            layer_inspect_enabled = report.LayerInspectEnabled,
            inspection_observed = report.InspectionObserved,
            inspection_observed_unix = report.InspectionObservedUnix,
            first_layer_result = report.FirstLayerResult,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/first-layer", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/first-layer", payload, status);
        return ok;
    }

    /// <summary>BRIDGE V2b (2026.1207, contract §F.38): photo
    /// for one finished or failed print. The JPEG rides as
    /// base64, like the bed snapshot; when there is no photo
    /// the base64 is null and photo_status says why
    /// ("no_camera" | "failed"). A report the dashboard never
    /// receives is queued, not lost.</summary>
    public async Task<bool> ReportJobPhotoAsync(string jobId, string jobStatus, string printer, string photoStatus, string? photoBase64, long capturedUnix, CancellationToken ct)
    {
        var payload = new
        {
            job_id = jobId,
            job_status = jobStatus,
            printer_name = printer,
            photo_status = photoStatus,
            photo_base64 = photoBase64,
            captured_unix = capturedUnix,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/job-photo", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/job-photo", payload, status);
        return ok;
    }

    /// <summary>BRIDGE V2b (2026.1207, contract §F.41):
    /// temperature-watch alert for one job — a nozzle/bed
    /// channel held outside its band (target ±15%, ±10 °C
    /// floor) for 2 minutes while printing, so the bridge
    /// paused the print. The band + target travel with the
    /// alert so the numbers are always visible. A report the
    /// dashboard never receives is queued, not lost.</summary>
    public async Task<bool> ReportTemperatureAlertAsync(string jobId, string printer, IReadOnlyList<string> channels, IReadOnlyList<double?> liveTemps, IReadOnlyList<double?> targetTemps, IReadOnlyList<double> bands, int sustainedSeconds, string action, CancellationToken ct)
    {
        var payload = new
        {
            job_id = jobId,
            printer,
            channels,
            live_temps = liveTemps,
            target_temps = targetTemps,
            bands,
            sustained_seconds = sustainedSeconds,
            action,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/temperature-alert", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/temperature-alert", payload, status);
        return ok;
    }

    /// <summary>BRIDGE V2b (2026.1207, contract §F.46):
    /// chamber warning for one start — ABS/ASA with a cold
    /// chamber. Warn only; the print proceeds. A report the
    /// dashboard never receives is queued, not lost.</summary>
    public async Task<bool> ReportChamberWarningAsync(string jobId, string printer, string material, double liveChamber, double fileChamber, string reason, CancellationToken ct)
    {
        var payload = new
        {
            job_id = jobId,
            printer,
            material,
            live_chamber_temp = liveChamber,
            file_chamber_temp = fileChamber,
            reason,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/chamber-warning", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/chamber-warning", payload, status);
        return ok;
    }

    /// <summary>BRIDGE V2b (2026.1207, contract §F.44):
    /// maintenance-hours report for one printer — the hours
    /// and their basis, plus the due list (empty until a
    /// printer reports an interval; the dashboard decides
    /// due-ness from these hours). Reported at most once a
    /// day per printer by the Worker. A report the dashboard
    /// never receives is queued, not lost.</summary>
    public async Task<bool> ReportMaintenanceAsync(MaintenanceReport report, CancellationToken ct)
    {
        var payload = new
        {
            printer = report.Printer,
            print_hours = report.PrintHours,
            print_hours_basis = report.PrintHoursBasis,
            due_items = report.DueItems,
            intervals_source = report.IntervalsSource,
            note = report.Note,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/maintenance", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/maintenance", payload, status);
        return ok;
    }

    /// <summary>BRIDGE V2b (2026.1207, contract §F.45):
    /// timelapse for one finished print. The file rides as
    /// base64 when it fits the 25 MiB upload cap; over the cap
    /// the report is metadata-only (filename, size, SHA-256)
    /// with status "too_large" and the file stays in the local
    /// cache. "not_produced" when the printer made none (a U1
    /// has no timelapse source). A report the dashboard never
    /// receives is queued, not lost.</summary>
    public async Task<bool> ReportJobMediaAsync(string jobId, string printer, string mediaKind, string status, string? fileName, long? sizeBytes, string? sha256, string? mediaBase64, CancellationToken ct)
    {
        var payload = new
        {
            job_id = jobId,
            printer,
            media_kind = mediaKind,
            status,
            file_name = fileName,
            size_bytes = sizeBytes,
            sha256,
            media_base64 = mediaBase64,
        };
        var (ok, sendStatus, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/job-media", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/job-media", payload, sendStatus);
        return ok;
    }

    /// <summary>BRIDGE V2b (2026.1207, contract §F.40):
    /// printer-storage report — a warn/critical state, or the
    /// result of a prune (which files were deleted, how many
    /// bytes they freed). A report the dashboard never
    /// receives is queued, not lost.</summary>
    public async Task<bool> ReportPrinterStorageAsync(string printer, long? freeBytes, long? totalBytes, string state, IReadOnlyList<string> prunedFiles, long freedBytes, CancellationToken ct)
    {
        var payload = new
        {
            printer,
            free_bytes = freeBytes,
            total_bytes = totalBytes,
            state,
            pruned_files = prunedFiles,
            freed_bytes = freedBytes,
        };
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/printer-storage", payload, ct);
        if (!ok) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/printer-storage", payload, status);
        return ok;
    }

    /// <summary>Farm controls (DRAFT 2026-10-29, not yet
    /// compile-verified): poll GET farm/controls. The
    /// dashboard serves pending control intents recorded by
    /// the Lights / Home / Power buttons; each entry names a
    /// printer (IP + name) and a command. Returns null on any
    /// failure (caller logs the reason). The dashboard clears
    /// a control from pending when its report arrives, so a
    /// failed report simply retries on the next poll.</summary>
    public async Task<(List<FarmControl>? Controls, string? Problem)> PollFarmControlsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get, "/wp-json/c3d-shipping/v1/farm/controls", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<FarmControl>(), null);
            if (status == System.Net.HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "farm controls"));
            if (status == System.Net.HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"Farm control poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var controls = new List<FarmControl>();
            // 2026.1212.1527: dashboard auto-reset state rides
            // every controls poll so OFF/ON is known bridge-side
            // even if the cancel control was missed.
            if (doc.RootElement.TryGetProperty("auto_reset_enabled", out var are))
            {
                // bool, number (1/0), or string ("1"/"0"/
                // "true"/"false") — dashboard option storage
                // can serve any of the three shapes.
                bool? autoReset = are.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number => are.TryGetDouble(out var n) ? n != 0 : null,
                    JsonValueKind.String => (are.GetString()?.Trim().ToLowerInvariant()) switch
                    { "1" or "true" or "yes" or "on" => true, "0" or "false" or "no" or "off" or "" => false, _ => null },
                    _ => null,
                };
                long cancelledAt = doc.RootElement.TryGetProperty("auto_reset_cancelled_at", out var ca) && ca.TryGetInt64(out var cav) ? cav : 0;
                long cancelledSeq = doc.RootElement.TryGetProperty("auto_reset_cancelled_seq", out var cs) && cs.TryGetInt64(out var csv) ? csv : 0;
                if (autoReset == true) ResetLadderState.NoteAutoResetOn();
                else if (autoReset == false)
                {
                    if (!ResetLadderState.AutoResetOff) ResetLadderState.ClearAll(cancelledAt, cancelledSeq);
                    else ResetLadderState.NoteCancelledThreshold(cancelledAt, cancelledSeq);
                }
            }
            if (doc.RootElement.TryGetProperty("controls", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var control = JsonSerializer.Deserialize<FarmControl>(el.GetRawText(), JsonOptions);
                    if (control is not null) controls.Add(control);
                }
            }
            return (controls, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned a farm control list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>Farm controls (DRAFT 2026-10-29): report one
    /// control outcome to POST farm/control-report. The
    /// dashboard records it as the control's confirmation and
    /// clears the pending intent. ok=false never claims the
    /// control worked — the detail says why it did not.</summary>
    public async Task<bool> ReportControlAsync(string printerIp, string command, bool ok, string detail, CancellationToken ct, string? controlId = null)
    {
        // control_id: exact ack correlation. null = legacy
        // (field omitted, dashboard FIFO fallback); "" =
        // synthetic outcome ack consuming no pending control.
        var payload = new Dictionary<string, object?>
        {
            ["printer_ip"] = printerIp, ["command"] = command,
            ["ok"] = ok, ["detail"] = detail,
        };
        if (controlId is not null) payload["control_id"] = controlId;
        var (sent, sendStatus, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/control-report", payload, ct);
        // OFFLINE-FIRST QUEUE (V2a, §F.27): a control
        // outcome the dashboard never received is queued,
        // not lost — otherwise the pending intent would
        // sit uncleared forever.
        if (!sent) MaybeOutbox("/wp-json/c3d-shipping/v1/farm/control-report", payload, sendStatus);
        return sent;
    }

    /// <summary>FIRMWARE PUSH (2026.1206.1809-firmware-push,
    /// CONTRACT.md §V.1): report one firmware-push status to
    /// POST farm/control-report — the same endpoint as
    /// ReportControlAsync, plus the `status` field (one of
    /// firmware_downloading / firmware_verifying /
    /// firmware_installing / firmware_rebooting / firmware_done
    /// / firmware_failed). command is always "firmware_push".
    /// ok is true for the intermediate statuses and
    /// firmware_done, false for firmware_failed. The first
    /// report clears the pending intent, exactly like every
    /// other control; later reports update the rollout record.
    /// `status` is sent ONLY here — ReportControlAsync keeps
    /// sending exactly the §F.1 four fields.</summary>
    public async Task<bool> ReportFirmwareControlAsync(string printerIp, string status, bool ok, string detail, string? rolloutId, CancellationToken ct, string? controlId = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["printer_ip"] = printerIp, ["command"] = "firmware_push",
            ["status"] = status, ["ok"] = ok, ["detail"] = detail,
            ["rollout_id"] = rolloutId ?? "",
        };
        if (controlId is not null) payload["control_id"] = controlId;
        var (sent, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/control-report", payload, ct);
        return sent;
    }

    /// <summary>Bridge OCR stage: poll GET bridge/ocr-jobs.
    /// Returns null on any failure (caller logs the reason).
    /// Response shape, per the dashboard 2046 spec:
    /// { "jobs": [ { "job_id", "gmail_id", "pdf_b64",
    /// "file_name" } ] }. No new auth: the same Bearer key
    /// as every other request, via Request().</summary>
    public async Task<(List<OcrJob>? Jobs, string? Problem)> PollOcrJobsAsync(CancellationToken ct)
    {
        var (ok, status, body) = await SendAsync(HttpMethod.Get, "/wp-json/c3d-shipping/v1/bridge/ocr-jobs", null, ct);
        if (!ok)
        {
            if (ParseAuthorizationGate(status, body) is string gate)
                return (new List<OcrJob>(), null);
            if (status == System.Net.HttpStatusCode.NotFound)
                return (null, NotInstalledProblem(body, "OCR"));
            if (status == System.Net.HttpStatusCode.Unauthorized)
                return (null, "Bridge API key was rejected by the dashboard.");
            return (null, $"OCR job poll failed ({(int)status}): {Trim(body)}");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var jobs = new List<OcrJob>();
            if (doc.RootElement.TryGetProperty("jobs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var job = JsonSerializer.Deserialize<OcrJob>(el.GetRawText(), JsonOptions);
                    if (job is not null) jobs.Add(job);
                }
            }
            return (jobs, null);
        }
        catch (Exception ex)
        {
            return (null, $"Dashboard returned an OCR job list the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>Bridge OCR stage: report one OCR job to POST
    /// bridge/ocr-report. Request shape, per the dashboard
    /// 2046 spec: { "job_id", "text", "engine": "tesseract" }.
    /// ONLY extracted text is ever sent — never the PDF, never
    /// the rendered image, never any other PDF content.
    /// NOTE (honest limit): the dashboard route today reads
    /// only job_id and text and marks the job done on any
    /// report, so the status/reason fields below are ignored
    /// server-side for now — but sending the report is still
    /// what stops a failed job being re-sent in a loop, and
    /// the reason is logged locally by the caller. A future
    /// dashboard change may store the reason.</summary>
    public async Task<(bool Ok, string Reason)> ReportOcrAsync(
        string jobId, string text, string engine, string status, string reason, CancellationToken ct)
    {
        var (ok, code, body) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/bridge/ocr-report",
            new { job_id = jobId, text, engine, status, reason }, ct);
        return ok ? (true, "") : (false, $"OCR report answered {(int)code}: {Trim(body)}");
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139,
    /// CONTRACT.md §Q.3): report a self-test run to POST
    /// bridge/self-test. overall is "pass" / "fail"; each
    /// check carries check / printer_ip / printer_name /
    /// result ("pass" / "fail" / "skip") / detail. NOTE
    /// for the contract checker: this method contains
    /// ONLY the payload anonymous object and the
    /// check-item anonymous objects — no other `new {`
    /// anywhere in it, or their keys would be mistaken
    /// for sent keys and fail the check.</summary>
    public async Task<bool> ReportSelfTestAsync(IReadOnlyList<SelfTestCheck> checks, string overall, CancellationToken ct)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/bridge/self-test",
            new
            {
                machine_id = _machineId ?? "",
                machine_name = _machineName ?? _bridgeName,
                version = Program.Version,
                ran_unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                overall,
                checks = checks.Select(c => new
                {
                    check = c.Check,
                    printer_ip = c.PrinterIp,
                    printer_name = c.PrinterName,
                    result = c.Result,
                    detail = c.Detail,
                }),
            }, ct);
        return ok;
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139,
    /// CONTRACT.md §Q.4): report one error to POST
    /// bridge/error-report. The bridge reports ALL errors
    /// here; the dashboard stores them and NOTIFIES (a
    /// visible alert, not a silent list). error_code is one
    /// of the contract's words; severity "error" /
    /// "warning"; source "slice" / "upload" / "mqtt" /
    /// "printer" / "slicer_config" / "self_test" /
    /// "install" / "bridge". job_id / slice_job_id are ''
    /// when unrelated. NOTE for the contract checker: this
    /// method contains ONLY the payload anonymous object —
    /// no other `new {` anywhere in it.</summary>
    /// <summary>AI FAILURE DETECTION (2026.1206.1807-
    /// failure-detection, CONTRACT.md §U.1): report one
    /// confirmed detection (two consecutive frames — the
    /// rule lives in FailureDetector) to the dashboard
    /// farm/failure-detection route. Returns (ok, status);
    /// a 404 means the dashboard does not have the route yet
    /// (the caller latches it like the bed-snapshot route).
    /// The snapshot is validated the way the route requires
    /// it — Base64 JPEG, 100 bytes–2 MB, SOI marker — and an
    /// invalid snapshot is never sent (returned as
    /// BadRequest without a request). auto_paused is true
    /// ONLY when the bridge actually paused the printer for
    /// this detection; in alerts-only mode it is false.</summary>
    public async Task<(bool Ok, System.Net.HttpStatusCode Status)> ReportFailureDetectionAsync(
        string jobId, string printerName, string printerIp, string printerType,
        string failureType, int confidence, long detectedUnix, int progressPercent,
        string snapshotBase64, string snapshotSource, bool autoPaused, CancellationToken ct)
    {
        byte[] snapBytes;
        try { snapBytes = Convert.FromBase64String(snapshotBase64 ?? ""); }
        catch { return (false, System.Net.HttpStatusCode.BadRequest); }
        if (snapBytes.Length < 100 || snapBytes.Length > 2_000_000 ||
            snapBytes[0] != 0xFF || snapBytes[1] != 0xD8)
            return (false, System.Net.HttpStatusCode.BadRequest);
        var (ok, status, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/farm/failure-detection",
            new
            {
                job_id = jobId,
                printer_name = printerName,
                printer_ip = printerIp,
                printer_type = printerType,
                failure_type = failureType,
                confidence,
                detected_unix = detectedUnix,
                progress_percent = progressPercent,
                snapshot_base64 = snapshotBase64,
                snapshot_source = snapshotSource,
                auto_paused = autoPaused,
            }, ct);
        return (ok, status);
    }

    public async Task<bool> ReportErrorAsync(string errorCode, string severity, string source,
        string message, string detail, string jobId, string sliceJobId, CancellationToken ct)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/bridge/error-report?bridge=" + Uri.EscapeDataString(_bridgeName),
            new
            {
                machine_id = _machineId ?? "",
                machine_name = _machineName ?? _bridgeName,
                version = Program.Version,
                error_code = errorCode,
                severity,
                source,
                message,
                detail,
                occurred_unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                job_id = jobId,
                slice_job_id = sliceJobId,
            }, ct);
        return ok;
    }

    public async Task<bool> ReportJobAsync(JobReport report, CancellationToken ct)
    {
        var (ok, _, _) = await SendAsync(HttpMethod.Post, "/wp-json/c3d-shipping/v1/bridge/job-report",
            new
            {
                job_key = report.JobKey,
                order_id = report.OrderId,
                printer_name = report.PrinterName,
                status = report.Status,
                progress_percent = report.ProgressPercent,
                reason = report.Reason,
                snapshot_base64 = report.SnapshotBase64,
            }, ct);
        return ok;
    }

    /// <summary>Download a dashboard-hosted print file to a local
    /// path, with the same Bearer auth as every other request.
    /// A relative file_url is resolved against the dashboard base
    /// URL. When file_sha256 is supplied, the download is verified
    /// against it; a mismatch deletes the file and fails — a
    /// corrupted file is never sent to a printer.</summary>
    public async Task<(bool Ok, string Reason)> DownloadFileAsync(
        string fileUrl, string destPath, string expectedSha256, CancellationToken ct)
    {
        var url = fileUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? fileUrl
            : _baseUrl + (fileUrl.StartsWith("/") ? fileUrl : "/" + fileUrl);
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            // 2026.1202.1785-fleet-hub-parity (G10): the
            // Bearer key goes ONLY to the dashboard. This
            // method also downloads from dashboard-supplied
            // external URLs (source_url) — sending the
            // bridge's API key to a third-party host would
            // leak it. A relative URL is always a dashboard
            // URL (resolved against _baseUrl above); an
            // absolute URL carries the key only when it
            // starts with the dashboard base URL.
            var isDashboardUrl = url.StartsWith(_baseUrl, StringComparison.OrdinalIgnoreCase);
            if (isDashboardUrl && !string.IsNullOrEmpty(_apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
                return (false, $"File download answered {(int)res.StatusCode}.");
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            await using (var fs = File.Create(destPath))
            {
                await res.Content.CopyToAsync(fs, ct);
            }
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                using var sha = System.Security.Cryptography.SHA256.Create();
                await using var fs = File.OpenRead(destPath);
                var hash = Convert.ToHexString(await sha.ComputeHashAsync(fs, ct)).ToLowerInvariant();
                if (!string.Equals(hash, expectedSha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
                {
                    try { File.Delete(destPath); } catch { /* best effort */ }
                    return (false, "Downloaded file failed its SHA-256 check; the file was discarded, not printed.");
                }
            }
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"File download failed: {ex.Message}");
        }
    }

    private static string Trim(string s) => s.Length <= 200 ? s : s[..200] + "…";

    public void Dispose()
    {
        _http.Dispose();
        _httpLarge.Dispose();
    }
}
