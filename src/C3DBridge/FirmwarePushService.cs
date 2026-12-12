// C3D Print Bridge — firmware push to a Snapmaker U1 running Paxx
// firmware (2026.1206.1809-firmware-push, CONTRACT.md §V).
//
// TRANSPORT — firmware-config POST first, SSH fallback. Both are
// proven from Paxx's own code (read Dec 6, 2026; repo
// paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware):
//   * POST http://<printer-ip>/firmware-config/api/upgrade/url with
//     JSON {"url": ...} — firmware-config.py handle_upgrade_url
//     runs the upgrade_url shell from 30_upgrade.yaml (curl to
//     /userdata/url_upgrade.bin, size >= 50 MB, systemUpgrade.sh)
//     and streams plain-text output; the stop token is
//     "upgrade soc finish, prepare to reboot". The service binds
//     127.0.0.1:9091 and nginx proxies /firmware-config/api/ to
//     it, behind an auth_request to Moonraker /access/user — so
//     the bridge attaches the same Moonraker auth it already
//     uses. The POST runs download + install atomically, so the
//     bridge cannot verify exact size/SHA256 pre-install; it
//     HEADs the URL first (refuses on an explicit size
//     mismatch) and the post-reboot version check is the
//     authoritative verification.
//   * SSH (SSH.NET) fallback when the POST endpoint is unusable
//     (refused / timeout / 404 / 401 / 403). Over SSH the bridge
//     runs the equivalent of Paxx's own upgrade_url: curl to
//     /userdata/fw_push.bin, verify size (>= 50 MB, must equal
//     firmware_size when given) and SHA256 (when given), then
//     /home/lava/bin/systemUpgrade.sh upgrade all
//     /userdata/fw_push.bin. A POST that connected but failed
//     (download error, ERROR: line) is terminal and is NOT
//     retried over SSH — the failure is in the URL/payload, not
//     the transport.
// The bridge NEVER transfers the 256 MB .bin through itself:
// the printer downloads it direct from the release host, on
// either transport. The SSH root password NEVER leaves the PC
// and NEVER goes to the dashboard (it is used in-process only,
// never logged, never in any payload). Host key:
// trust-on-first-use, pinned in bridge-config — never blindly
// accepted, and a changed key refuses the push.
//
// SAFETY GATES (re-checked immediately before executing, even
// when the dashboard already checked): printer idle via
// Moonraker (not printing, not paused, no job assigned that
// would auto-send); bridge not mid-update; one push per printer
// at a time; U1-on-Paxx eligibility from the live version
// string containing "paxx". Done is reported ONLY when the
// live version after the reboot equals the target (the
// firmware-config build_version field, exact match first).
// A lost connection AFTER the stop token is expected (reboot);
// BEFORE it is a failure ("connection lost during install;
// check the printer").

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using C3DBridge.Printers;

namespace C3DBridge;

/// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.2):
/// the per-printer firmware-push report the Worker overlays
/// onto the status push. SshReachable null = unprobed (false +
/// an empty error is the same thing on the wire).</summary>
public sealed record FirmwarePushReport(bool? SshReachable, string SshError, string PushState, string PushDetail);

/// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.1):
/// a firmware_push control, already resolved to its printer.
/// 2026.1206.1810-firmware-compat-gate: FirmwareModel is the
/// target printer model the dashboard names ("snapmaker-u1");
/// the service re-verifies it against the file name at
/// execution. It is a trailing optional parameter so older
/// call sites still compile — a request that omits it is
/// refused by Gate 6, never defaulted.</summary>
public sealed record FirmwarePushRequest(
    string PrinterIp,
    string PrinterName,
    string FirmwareUrl,
    string FirmwareVersion,
    string? FirmwareSha256,
    long? FirmwareSize,
    string FirmwareProfile,
    string FirmwareChannel,
    string RolloutId,
    string FirmwareModel = "",
    string? ControlId = null);

/// <summary>2026.1206.1809-firmware-push: one transport run's
/// outcome. TransportUnavailable means the transport itself
/// could not be used (POST endpoint refused/unreachable, SSH
/// connect/auth/key failure) — the service falls back to SSH
/// only in that case; a connected-but-failed run is terminal.</summary>
public enum PushOutcome { Installed, Failed, EndedWithoutToken }

public sealed record PushRunResult(PushOutcome Outcome, string Detail, bool TransportUnavailable);

/// <summary>2026.1206.1809-firmware-push: one push transport.
/// Runs the download + install for the given URL, calling
/// onPhase ("downloading" / "verifying" / "installing") as it
/// enters each phase. Installed = the stop token was seen (the
/// printer is rebooting). EndedWithoutToken = the install
/// ended with success but no reboot signal — the caller still
/// verifies by version. Failed = the detail says why.</summary>
public interface IFirmwarePushTransport
{
    Task<PushRunResult> RunAsync(string firmwareUrl, long? expectedSize, string? expectedSha256, Func<string, Task> onPhase, CancellationToken ct);
}

/// <summary>2026.1206.1809-firmware-push: one SSH session
/// (real: SSH.NET; harness: fake). RunCommandAsync runs a
/// command to completion. RunStreamingAsync runs a long
/// command, calling onLine per stdout line as it arrives, and
/// returns the exit code plus whether the connection dropped
/// mid-command (the printer rebooting under the install).</summary>
public interface ISshSession : IDisposable
{
    Task<(int ExitCode, string Stdout, string Stderr)> RunCommandAsync(string command, CancellationToken ct);
    Task<(int ExitCode, bool ConnectionDropped)> RunStreamingAsync(string command, Action<string> onLine, CancellationToken ct);
}

/// <summary>2026.1206.1809-firmware-push: opens an SSH
/// session. hostKeyReceived is called with the server's
/// SHA256 fingerprint; it returns true to trust the key
/// (the caller's TOFU/pin check) and false to refuse it.</summary>
public interface ISshSessionFactory
{
    ISshSession Connect(string host, int port, string username, string password, TimeSpan connectTimeout, Func<string, bool> hostKeyReceived, CancellationToken ct);
}

/// <summary>2026.1206.1809-firmware-push: the real SSH.NET
/// session (thin wrapper — connect, run, stream). All
/// failure mapping to plain words lives in the transports
/// and the service, never here.</summary>
public sealed class SshNetSessionFactory : ISshSessionFactory
{
    public ISshSession Connect(string host, int port, string username, string password, TimeSpan connectTimeout, Func<string, bool> hostKeyReceived, CancellationToken ct)
    {
        var connectionInfo = new ConnectionInfo(host, port, username, new PasswordAuthenticationMethod(username, password))
        {
            Timeout = connectTimeout,
        };
        var client = new SshClient(connectionInfo);
        client.HostKeyReceived += (_, e) =>
        {
            // SSH.NET 2025 renders the SHA256 fingerprint as
            // its base64 string already (not bytes); the
            // stored pin is that rendering with the SHA256:
            // prefix, compared exactly.
            e.CanTrust = hostKeyReceived("SHA256:" + e.FingerPrintSHA256);
        };
        try
        {
            client.Connect();
        }
        catch
        {
            client.Dispose();
            throw;
        }
        return new SshNetSession(client);
    }
}

internal sealed class SshNetSession : ISshSession
{
    private readonly SshClient _client;

    public SshNetSession(SshClient client) => _client = client;

    public void Dispose() => _client.Dispose();

    public async Task<(int ExitCode, string Stdout, string Stderr)> RunCommandAsync(string command, CancellationToken ct)
    {
        // SSH.NET's RunCommand is synchronous; the push already
        // runs on a background task, so a pool thread is fine.
        return await Task.Run(() =>
        {
            using var cmd = _client.RunCommand(command);
            return (cmd.ExitStatus ?? -1, cmd.Result, cmd.Error);
        }, ct);
    }

    public async Task<(int ExitCode, bool ConnectionDropped)> RunStreamingAsync(string command, Action<string> onLine, CancellationToken ct)
    {
        using var cmd = _client.CreateCommand(command);
        var ar = cmd.BeginExecute();
        var dropped = false;
        try
        {
            using var reader = new StreamReader(cmd.OutputStream, Encoding.UTF8);
            string? line;
            while ((line = await reader.ReadLineAsync().WaitAsync(ct)) is not null)
                onLine(line);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is SshConnectionException or SshException or IOException or ObjectDisposedException)
        {
            // The printer rebooted under the install (or the
            // link died): the stream ends without EOF. The
            // caller decides by the stop token, not by this.
            dropped = true;
        }
        int exit;
        try
        {
            cmd.EndExecute(ar);
            exit = cmd.ExitStatus ?? -1;
        }
        catch (Exception ex) when (ex is SshConnectionException or SshException or IOException or ObjectDisposedException)
        {
            dropped = true;
            exit = -1;
        }
        return (exit, dropped);
    }
}

/// <summary>2026.1206.1809-firmware-push: the firmware-config
/// POST transport (CONTRACT.md §V). postFunc is the adapter's
/// PostFirmwareConfigUpgradeAsync (same assembly in
/// production); headFunc HEADs the release URL for the
/// pre-flight size check. Both are injected so the harness
/// can drive this transport with canned streams.</summary>
public sealed class FirmwareConfigPostTransport : IFirmwarePushTransport
{
    private readonly Func<string, CancellationToken, Task<(bool Ok, string? Error, HttpResponseMessage? Response)>> _postFunc;
    private readonly Func<string, CancellationToken, Task<long?>> _headFunc;

    public FirmwareConfigPostTransport(
        Func<string, CancellationToken, Task<(bool Ok, string? Error, HttpResponseMessage? Response)>> postFunc,
        Func<string, CancellationToken, Task<long?>> headFunc)
    {
        _postFunc = postFunc;
        _headFunc = headFunc;
    }

    public async Task<PushRunResult> RunAsync(string firmwareUrl, long? expectedSize, string? expectedSha256, Func<string, Task> onPhase, CancellationToken ct)
    {
        // Pre-flight: the POST runs download + install
        // atomically, so this HEAD is the only pre-install size
        // check. An explicit mismatch refuses (the URL points
        // at the wrong file — SSH would fail the same way). A
        // HEAD that fails or carries no length never blocks.
        if (expectedSize is > 0)
        {
            var reported = await _headFunc(firmwareUrl, ct);
            if (reported is not null && reported.Value != expectedSize.Value)
                return new PushRunResult(PushOutcome.Failed,
                    $"the release host reports the firmware file as {reported.Value} bytes, but the push expects {expectedSize.Value} bytes — the URL may point at the wrong file.", false);
        }
        await onPhase("downloading");
        var (ok, error, response) = await _postFunc(firmwareUrl, ct);
        if (!ok || response is null)
            // The endpoint itself is unusable (refused,
            // timeout, 404, 401/403, redirect) — the service
            // falls back to SSH.
            return new PushRunResult(PushOutcome.Failed, error ?? "the firmware-config service did not answer.", true);
        using (response)
        {
            var tokenSeen = false;
            var successSeen = false;
            string? errorLine = null;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string? line;
                while ((line = await reader.ReadLineAsync().WaitAsync(ct)) is not null)
                {
                    if (line.Contains(FirmwarePushService.StopToken, StringComparison.Ordinal))
                        tokenSeen = true;
                    if (line.Contains("Starting upgrade", StringComparison.Ordinal))
                        await onPhase("installing");
                    if (line.StartsWith("ERROR:", StringComparison.Ordinal) && errorLine is null)
                        errorLine = line;
                    if (line.StartsWith("SUCCESS:", StringComparison.Ordinal))
                        successSeen = true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // The stream broke mid-install. After the stop
                // token that is the expected reboot; before it,
                // it is a failure.
                if (tokenSeen)
                    return new PushRunResult(PushOutcome.Installed, "the install reached the reboot signal; the connection closed as the printer rebooted.", false);
                return new PushRunResult(PushOutcome.Failed, "connection lost during install; check the printer.", false);
            }
            if (tokenSeen)
                return new PushRunResult(PushOutcome.Installed, "the install reached the reboot signal.", false);
            if (errorLine is not null)
                // A connected-but-failed POST is terminal: the
                // failure is in the URL/payload, not the
                // transport — SSH would fail the same way.
                return new PushRunResult(PushOutcome.Failed, errorLine, false);
            if (successSeen)
                return new PushRunResult(PushOutcome.EndedWithoutToken, "the install ended without the reboot signal — verifying by version.", false);
            return new PushRunResult(PushOutcome.Failed, "the firmware-config service ended the install without a result; check the printer.", false);
        }
    }
}

/// <summary>2026.1206.1809-firmware-push: the SSH transport
/// (CONTRACT.md §V) — the equivalent of Paxx's own
/// upgrade_url, run over SSH: curl, size + SHA256 verify,
/// systemUpgrade.sh. The host-key check is the caller's
/// TOFU/pin rule: getPinnedKey null on first sight pins the
/// key seen (savePinnedKey), a different key refuses.</summary>
public sealed class SshPushTransport : IFirmwarePushTransport
{
    private readonly ISshSessionFactory _factory;
    private readonly string _host;
    private readonly string _password;
    private readonly Func<string?> _getPinnedKey;
    private readonly Action<string> _savePinnedKey;

    public SshPushTransport(ISshSessionFactory factory, string host, string password, Func<string?> getPinnedKey, Action<string> savePinnedKey)
    {
        _factory = factory;
        _host = host;
        _password = password;
        _getPinnedKey = getPinnedKey;
        _savePinnedKey = savePinnedKey;
    }

    public async Task<PushRunResult> RunAsync(string firmwareUrl, long? expectedSize, string? expectedSha256, Func<string, Task> onPhase, CancellationToken ct)
    {
        string? keyMismatchSeen = null;
        ISshSession session;
        try
        {
            session = _factory.Connect(_host, 22, "root", _password, TimeSpan.FromSeconds(30),
                fp =>
                {
                    var pinned = _getPinnedKey();
                    if (pinned is null)
                    {
                        _savePinnedKey(fp);
                        return true;
                    }
                    if (string.Equals(pinned, fp, StringComparison.Ordinal))
                        return true;
                    keyMismatchSeen = fp;
                    return false;
                }, ct);
        }
        catch (SshAuthenticationException)
        {
            return new PushRunResult(PushOutcome.Failed, "SSH authentication failed — check the root password for this printer in bridge-config (firmware_ssh_password, default snapmaker).", true);
        }
        catch (Exception) when (keyMismatchSeen is not null)
        {
            return new PushRunResult(PushOutcome.Failed, $"The printer's SSH host key changed (now {keyMismatchSeen}) — the push was refused. Check the printer before trusting a new key.", true);
        }
        catch (Exception ex) when (ex is SshConnectionException or SshException or SocketException or IOException or TimeoutException)
        {
            return new PushRunResult(PushOutcome.Failed, $"SSH unreachable — the printer did not answer on port 22 ({FirmwarePushService.Trim(ex.Message)}). Enable Root Access on the printer (Settings > Maintenance > Root Access).", true);
        }
        using (session)
        {
            await onPhase("downloading");
            var (dlExit, _, dlErr) = await session.RunCommandAsync(
                $"curl -L -f --max-time 1500 -o /userdata/fw_push.bin {FirmwarePushService.ShellQuote(firmwareUrl)}", ct);
            if (dlExit != 0)
                return new PushRunResult(PushOutcome.Failed,
                    $"the printer could not download the firmware file (curl exit {dlExit}{(string.IsNullOrWhiteSpace(dlErr) ? "" : ": " + FirmwarePushService.Tail(dlErr, 300))}).", false);
            await onPhase("verifying");
            var (szExit, szOut, _) = await session.RunCommandAsync("stat -c%s /userdata/fw_push.bin", ct);
            if (szExit != 0 || !FirmwarePushService.TryParseSize(szOut, out var size))
                return new PushRunResult(PushOutcome.Failed, "could not read the downloaded file's size on the printer.", false);
            if (size < FirmwarePushService.MinFirmwareBytes)
                return new PushRunResult(PushOutcome.Failed, $"the downloaded file is only {size / 1024 / 1024} MB — expected at least 50 MB for a firmware file.", false);
            if (expectedSize is > 0 && size != expectedSize.Value)
                return new PushRunResult(PushOutcome.Failed, $"the downloaded file is {size} bytes, but the push expects {expectedSize.Value} bytes.", false);
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                var (shaExit, shaOut, _) = await session.RunCommandAsync("sha256sum /userdata/fw_push.bin", ct);
                if (shaExit != 0 || !FirmwarePushService.TryParseSha256(shaOut, out var actual))
                    return new PushRunResult(PushOutcome.Failed, "could not read the downloaded file's SHA256 on the printer.", false);
                if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    return new PushRunResult(PushOutcome.Failed, "the downloaded file's SHA256 does not match the release Checksums entry — the file may be corrupt or the wrong file.", false);
            }
            await onPhase("installing");
            var tokenSeen = false;
            var (exit, dropped) = await session.RunStreamingAsync(
                "/home/lava/bin/systemUpgrade.sh upgrade all /userdata/fw_push.bin",
                line =>
                {
                    if (line.Contains(FirmwarePushService.StopToken, StringComparison.Ordinal))
                        tokenSeen = true;
                }, ct);
            if (tokenSeen)
                return new PushRunResult(PushOutcome.Installed, "the install reached the reboot signal.", false);
            if (dropped)
                return new PushRunResult(PushOutcome.Failed, "connection lost during install; check the printer.", false);
            if (exit != 0)
                return new PushRunResult(PushOutcome.Failed, $"the install failed on the printer (systemUpgrade.sh exit {exit}).", false);
            return new PushRunResult(PushOutcome.EndedWithoutToken, "the install ended without the reboot signal — verifying by version.", false);
        }
    }
}

/// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V):
/// the push orchestration — gates, transport choice
/// (firmware-config POST first, SSH fallback), progress
/// reporting, reboot poll + version verify, and the
/// per-printer SSH probe + push state the status overlay
/// reads. One instance per bridge (owned by FarmPoller).
/// ExecutePushAsync never throws: every failure is a
/// firmware_failed report with a plain-words reason.</summary>
public sealed class FirmwarePushService
{
    public const string StopToken = "upgrade soc finish, prepare to reboot";
    public const long MinFirmwareBytes = 50L * 1024 * 1024;
    public const string DefaultSshPassword = "snapmaker";
    /// <summary>Reboot-poll cadence. Non-readonly on purpose:
    /// the harness shortens them (reflection) so a
    /// version-mismatch / never-comes-back test does not wait
    /// the production 10 minutes. Production values are the
    /// defaults below; nothing else ever writes them.</summary>
    internal static TimeSpan RebootPollTimeout = TimeSpan.FromMinutes(10);
    internal static TimeSpan RebootPollInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ProbeTtl = TimeSpan.FromMinutes(10);

    private readonly BridgeConfig _config;
    private readonly Func<string, string, string, string?, CancellationToken, string?, Task> _reportControl;
    private readonly Func<string, string, string?> _assignedJobFor;
    private readonly Func<bool> _bridgeUpdating;
    private readonly ISshSessionFactory _sshFactory;
    private readonly Func<SnapmakerAdapter, FirmwarePushRequest, IFirmwarePushTransport>? _postTransportFactory;
    private readonly Func<SnapmakerAdapter, FirmwarePushRequest, IFirmwarePushTransport>? _sshTransportFactory;

    private readonly object _gate = new();
    private readonly Dictionary<string, (string State, string Detail)> _pushState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (bool Reachable, string Error, DateTime At)> _sshProbe = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pinnedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>reportControl(printerIp, status, detail, ct)
    /// posts one firmware control report (status is one of
    /// the §V.1 words; ok is derived by the caller as
    /// status != firmware_failed). assignedJobFor(name, ip)
    /// names the job that would auto-send to this printer, or
    /// null when none. bridgeUpdating is true while the bridge
    /// itself is mid-update. The transport factories are
    /// harness seams (null = build the real transports).</summary>
    public FirmwarePushService(
        BridgeConfig config,
        Func<string, string, string, string?, CancellationToken, string?, Task> reportControl,
        Func<string, string, string?> assignedJobFor,
        Func<bool> bridgeUpdating,
        ISshSessionFactory sshFactory,
        Func<SnapmakerAdapter, FirmwarePushRequest, IFirmwarePushTransport>? postTransportFactory = null,
        Func<SnapmakerAdapter, FirmwarePushRequest, IFirmwarePushTransport>? sshTransportFactory = null)
    {
        _config = config;
        _reportControl = reportControl;
        _assignedJobFor = assignedJobFor;
        _bridgeUpdating = bridgeUpdating;
        _sshFactory = sshFactory;
        _postTransportFactory = postTransportFactory;
        _sshTransportFactory = sshTransportFactory;
    }

    // --- pure helpers (harness-tested) ---

    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    internal static string Trim(string value) => value.Length > 300 ? value[..300] : value;

    internal static string Tail(string value, int maxChars)
    {
        var flat = value.Replace("\r", " ").Replace("\n", " ").Trim();
        return flat.Length > maxChars ? flat[^maxChars..] : flat;
    }

    internal static bool IsValidFirmwareUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    // 2026.1206.1810-firmware-compat-gate: the Paxx release
    // asset name, the same shape the dashboard parses
    // (parse_paxx_asset_name). The file name is part of the
    // release-host URL, so it is evidence from the file
    // itself — not the dashboard's word — about which model,
    // profile and version the file really is.
    internal static bool TryParsePaxxAssetName(string fileName, out string profile, out string version)
    {
        profile = "";
        version = "";
        var m = Regex.Match((fileName ?? "").Trim(),
            @"^U1_(extended(?:-afc|-multiace)?)_([0-9]+\.[0-9]+\.[0-9]+-paxx12-(?:[0-9]+|develop-[0-9a-f]+))_upgrade\.bin$");
        if (!m.Success)
            return false;
        profile = m.Groups[1].Value;
        version = m.Groups[2].Value;
        return true;
    }

    internal static bool IsPaxxReleaseUrl(string url) =>
        (url ?? "").StartsWith("https://github.com/paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware/releases/download/", StringComparison.Ordinal);

    internal static bool IsValidSha256(string value) =>
        value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    internal static bool TryParseSize(string output, out long size)
    {
        size = 0;
        return long.TryParse((output ?? "").Trim(), out size);
    }

    internal static bool TryParseSha256(string output, out string hash)
    {
        hash = "";
        var first = (output ?? "").Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (first is null || !IsValidSha256(first))
            return false;
        hash = first.ToLowerInvariant();
        return true;
    }

    /// <summary>Eligibility from the live version strings
    /// (CONTRACT.md §V): Known = any version string was read
    /// at all; IsPaxx = any of them contains "paxx" (the
    /// firmware-config build_version tag, the Moonraker
    /// software_version, or any firmware-config Status value).</summary>
    internal static (bool Known, bool IsPaxx) ClassifyFirmware(string softwareVersion, IReadOnlyDictionary<string, string> firmwareConfig)
    {
        var values = new List<string>();
        if (!string.IsNullOrWhiteSpace(softwareVersion))
            values.Add(softwareVersion);
        if (firmwareConfig is not null)
            values.AddRange(firmwareConfig.Values.Where(v => !string.IsNullOrWhiteSpace(v)));
        if (values.Count == 0)
            return (false, false);
        return (true, values.Any(v => v.Contains("paxx", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Post-reboot version proof (CONTRACT.md §V):
    /// the target matches when the Moonraker software_version
    /// or any firmware-config value equals it (exact, case
    /// insensitive), or when a firmware-config value contains
    /// it (the tag embedded in a longer label). Returns the
    /// matching value, or "" when nothing matched.</summary>
    internal static string VersionMatch(string target, string softwareVersion, IReadOnlyDictionary<string, string> firmwareConfig)
    {
        var t = (target ?? "").Trim();
        if (t.Length == 0)
            return "";
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(softwareVersion))
            candidates.Add(softwareVersion.Trim());
        if (firmwareConfig is not null)
            candidates.AddRange(firmwareConfig.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()));
        foreach (var c in candidates)
            if (string.Equals(c, t, StringComparison.OrdinalIgnoreCase))
                return c;
        foreach (var c in candidates)
            if (c.Contains(t, StringComparison.OrdinalIgnoreCase))
                return c;
        return "";
    }

    /// <summary>HEAD the release URL for the POST pre-flight
    /// size check. Null = no usable answer (failed, non-2xx,
    /// no Content-Length) — never blocks the push.</summary>
    internal static async Task<long?> HeadContentLengthAsync(string url, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
                return null;
            return res.Content.Headers.ContentLength;
        }
        catch
        {
            return null;
        }
    }

    // --- config-backed secrets (never leave the PC) ---

    private string SshPasswordFor(string printerName)
    {
        var printer = _config.Printers.FirstOrDefault(p => string.Equals(p.Name, printerName, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(printer?.FirmwareSshPassword) ? DefaultSshPassword : printer!.FirmwareSshPassword!;
    }

    private string? PinnedKeyFor(string printerName)
    {
        lock (_gate)
        {
            if (_pinnedKeys.TryGetValue(printerName, out var mem))
                return mem;
        }
        var printer = _config.Printers.FirstOrDefault(p => string.Equals(p.Name, printerName, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(printer?.FirmwareSshHostKey) ? null : printer!.FirmwareSshHostKey;
    }

    private void SavePinnedKey(string printerName, string fingerprint)
    {
        lock (_gate)
        {
            _pinnedKeys[printerName] = fingerprint;
        }
        try
        {
            // Load-modify-save against the CURRENT disk file, so
            // a tray Configure edit made since startup is not
            // clobbered by this bridge's stale in-memory copy.
            var (disk, _) = Config.Load();
            if (disk is null)
                return;
            var printers = disk.Printers.Select(p => string.Equals(p.Name, printerName, StringComparison.OrdinalIgnoreCase)
                ? p with { FirmwareSshHostKey = fingerprint }
                : p).ToList();
            if (printers.Count == disk.Printers.Count)
                Config.Save(disk with { Printers = printers });
        }
        catch (Exception ex)
        {
            // The pin still holds in memory for this run; the
            // next run re-trusts on first sight. Never fatal.
            Program.Log($"[firmware-push] Could not save the SSH host-key pin for '{printerName}' to bridge-config.json: {ex.Message}");
        }
    }

    // --- state + reporting ---

    private void SetPushState(string printerName, string state, string detail)
    {
        lock (_gate)
        {
            _pushState[printerName] = (state, detail);
        }
    }

    private (string State, string Detail) GetPushState(string printerName)
    {
        lock (_gate)
        {
            return _pushState.TryGetValue(printerName, out var s) ? s : ("none", "");
        }
    }

    private bool TryBeginPush(string printerName)
    {
        lock (_gate)
        {
            return _running.Add(printerName);
        }
    }

    private void EndPush(string printerName)
    {
        lock (_gate)
        {
            _running.Remove(printerName);
        }
    }

    // 2026.1212.1617-reaudit-fixes: control_id is threaded
    // per-push, never stored by IP — a refused second push
    // hijacked the running push's reports through the old
    // static map, and a finished push's id lingered for the
    // next legacy report at that (possibly reused) IP.
    private async Task ReportAsync(string printerIp, string status, string detail, string? rolloutId, string? controlId = null)
    {
        try
        {
            // The push owns its lifecycle, not the poll loop's
            // token: the final report goes out even when the
            // push itself timed out. The rollout id rides
            // along so the dashboard can attribute the report
            // to its rollout (a fleet runs several at once).
            await _reportControl(printerIp, status, detail, rolloutId, CancellationToken.None, string.IsNullOrWhiteSpace(controlId) ? null : controlId);
        }
        catch (Exception ex)
        {
            Program.Log($"[firmware-push] Control report '{status}' for {printerIp} failed to send: {ex.Message}");
        }
    }

    private async Task FailAsync(string printerName, string printerIp, string reason, string? rolloutId, string? controlId = null)
    {
        var detail = string.IsNullOrWhiteSpace(rolloutId) ? reason : $"{reason} (rollout {rolloutId})";
        SetPushState(printerName, "failed", detail);
        Program.Log($"[firmware-push] Push to '{printerName}' failed: {reason}");
        await ReportAsync(printerIp, "firmware_failed", detail, rolloutId, controlId);
    }

    private async Task OnPhaseAsync(string printerName, string printerIp, string phase, string target, string? rolloutId, string? controlId = null)
    {
        var status = phase switch
        {
            "downloading" => "firmware_downloading",
            "verifying" => "firmware_verifying",
            "installing" => "firmware_installing",
            _ => "",
        };
        if (status.Length == 0)
            return;
        var (current, _) = GetPushState(printerName);
        if (string.Equals(current, status.Replace("firmware_", ""), StringComparison.Ordinal))
            return;
        var detail = phase switch
        {
            "downloading" => $"downloading {target} onto the printer",
            "verifying" => $"verifying the downloaded {target} file",
            "installing" => $"installing {target}",
            _ => "",
        };
        if (!string.IsNullOrWhiteSpace(rolloutId))
            detail += $" (rollout {rolloutId})";
        SetPushState(printerName, status.Replace("firmware_", ""), detail);
        await ReportAsync(printerIp, status, detail, rolloutId, controlId);
    }

    // --- SSH probe (status payload) ---

    private async Task<(bool? Reachable, string Error)> ProbeSshAsync(SnapmakerAdapter adapter, CancellationToken ct)
    {
        var host = adapter.LiveIp ?? adapter.Ip;
        string? keyMismatchSeen = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            // Connect is synchronous SSH.NET work; run it off
            // the status tick so a slow handshake never stalls
            // the tick (the 5 s token bounds it either way).
            using var session = await Task.Run(() => _sshFactory.Connect(host, 22, "root", SshPasswordFor(adapter.Name), TimeSpan.FromSeconds(5),
                fp =>
                {
                    var pinned = PinnedKeyFor(adapter.Name);
                    if (pinned is null)
                    {
                        SavePinnedKey(adapter.Name, fp);
                        return true;
                    }
                    if (string.Equals(pinned, fp, StringComparison.Ordinal))
                        return true;
                    keyMismatchSeen = fp;
                    return false;
                }, cts.Token), cts.Token);
            return (true, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "SSH unreachable — the printer did not answer on port 22 within 5 seconds. Enable Root Access on the printer (Settings > Maintenance > Root Access).");
        }
        catch (SshAuthenticationException)
        {
            return (false, "SSH authentication failed — check the root password for this printer in bridge-config (firmware_ssh_password, default snapmaker).");
        }
        catch (Exception) when (keyMismatchSeen is not null)
        {
            return (false, $"The printer's SSH host key changed (now {keyMismatchSeen}) — the push was refused. Check the printer before trusting a new key.");
        }
        catch (Exception ex) when (ex is SshConnectionException or SshException or SocketException or IOException or TimeoutException)
        {
            return (false, $"SSH unreachable — the printer did not answer on port 22 ({Trim(ex.Message)}). Enable Root Access on the printer (Settings > Maintenance > Root Access).");
        }
        catch (Exception ex)
        {
            return (false, $"SSH error: {Trim(ex.Message)}");
        }
    }

    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.2):
    /// the per-printer report for the status overlay: the
    /// cached SSH probe (10-minute TTL; a stale probe re-runs
    /// here, 5 s timeout, never blocking the tick longer)
    /// plus the last push state. Never throws except on
    /// cancellation.</summary>
    public async Task<FirmwarePushReport> GetReportAsync(SnapmakerAdapter adapter, CancellationToken ct)
    {
        var (state, detail) = GetPushState(adapter.Name);
        (bool Reachable, string Error, DateTime At) cached;
        lock (_gate)
        {
            if (_sshProbe.TryGetValue(adapter.Name, out var c) && DateTime.UtcNow - c.At < ProbeTtl)
                return new FirmwarePushReport(c.Reachable, c.Error, state, detail);
            cached = _sshProbe.TryGetValue(adapter.Name, out var old) ? old : (false, "", DateTime.MinValue);
        }
        try
        {
            var (reachable, error) = await ProbeSshAsync(adapter, ct);
            if (reachable is not null)
            {
                lock (_gate)
                {
                    _sshProbe[adapter.Name] = (reachable.Value, error, DateTime.UtcNow);
                }
                return new FirmwarePushReport(reachable.Value, error, state, detail);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Program.Log($"[firmware-push] SSH probe for '{adapter.Name}' failed unexpectedly: {ex.Message}");
        }
        return new FirmwarePushReport(cached.At == DateTime.MinValue ? null : cached.Reachable, cached.Error, state, detail);
    }

    // --- the push ---

    private IFirmwarePushTransport BuildPostTransport(SnapmakerAdapter adapter, FirmwarePushRequest request) =>
        _postTransportFactory is not null
            ? _postTransportFactory(adapter, request)
            : new FirmwareConfigPostTransport(
                (url, ct) => adapter.PostFirmwareConfigUpgradeAsync(url, ct),
                HeadContentLengthAsync);

    private IFirmwarePushTransport BuildSshTransport(SnapmakerAdapter adapter, FirmwarePushRequest request)
    {
        if (_sshTransportFactory is not null)
            return _sshTransportFactory(adapter, request);
        var name = adapter.Name;
        return new SshPushTransport(_sshFactory, adapter.LiveIp ?? adapter.Ip, SshPasswordFor(name),
            () => PinnedKeyFor(name), fp => SavePinnedKey(name, fp));
    }

    private async Task<(bool Ok, string Matched, string Actual)> WaitForVersionAsync(SnapmakerAdapter adapter, string target, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + RebootPollTimeout;
        string lastActual = "";
        var everAnswered = false;
        while (DateTime.UtcNow < deadline)
        {
            adapter.InvalidateU1FirmwareCache();
            var (sw, _, cfg) = await adapter.QueryU1FirmwareAsync(ct);
            var matched = VersionMatch(target, sw, cfg);
            if (matched.Length > 0)
                return (true, matched, matched);
            if (!string.IsNullOrWhiteSpace(sw) || cfg.Count > 0)
            {
                everAnswered = true;
                lastActual = cfg.TryGetValue("build_version", out var bv) && !string.IsNullOrWhiteSpace(bv)
                    ? bv
                    : (!string.IsNullOrWhiteSpace(sw) ? sw : string.Join(", ", cfg.Values));
            }
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;
            await Task.Delay(remaining < RebootPollInterval ? remaining : RebootPollInterval, ct);
        }
        if (!everAnswered)
            return (false, "", "the printer did not come back after the reboot within 10 minutes; check the printer.");
        return (false, "", $"the printer came back but reports version {(string.IsNullOrWhiteSpace(lastActual) ? "unknown" : lastActual)}, not the target {target} — the install may not have applied; use the USB rollback path (the stock .bin from the firmware page, same USB steps).");
    }

    /// <summary>2026.1206.1809-firmware-push: execute one push
    /// end to end — gates, transport (POST first, SSH
    /// fallback), reboot poll + version verify. Never throws:
    /// every failure is a firmware_failed report with a
    /// plain-words reason. Runs on a background task (the
    /// FarmPoller starts it); the caller's token bounds the
    /// whole push (45 minutes from the poller).</summary>
    public async Task ExecutePushAsync(FirmwarePushRequest request, SnapmakerAdapter adapter, CancellationToken ct)
    {
        var name = adapter.Name;
        var ip = !string.IsNullOrWhiteSpace(request.PrinterIp) ? request.PrinterIp : (adapter.LiveIp ?? adapter.Ip);
        var target = (request.FirmwareVersion ?? "").Trim();
        var rollout = string.IsNullOrWhiteSpace(request.RolloutId) ? null : request.RolloutId.Trim();
        var controlId = string.IsNullOrWhiteSpace(request.ControlId) ? null : request.ControlId.Trim();
        if (!TryBeginPush(name))
        {
            // Refused WITHOUT touching the push state: the
            // running push owns it, and this refusal must not
            // overwrite its progress with a failure.
            var detail = "a firmware push is already running on this printer.";
            if (rollout is not null)
                detail += $" (rollout {rollout})";
            Program.Log($"[firmware-push] Push to '{name}' refused: {detail}");
            await ReportAsync(ip, "firmware_failed", detail, rollout, controlId);
            return;
        }
        try
        {
            SetPushState(name, "queued", $"push queued for {target}");
            // Gate 1: the bridge itself must not be mid-update —
            // its own updater would kill this process mid-push.
            if (_bridgeUpdating())
            {
                await FailAsync(name, ip, "the bridge is updating itself right now — try the firmware push again after the bridge restarts.", rollout, controlId);
                return;
            }
            // Gate 2: the fields, before anything talks to the
            // printer. The URL is executed on the printer, so
            // it is validated as an absolute http/https URL and
            // shell-quoted at use; a bad checksum is refused
            // rather than silently skipped.
            if (!IsValidFirmwareUrl(request.FirmwareUrl ?? ""))
            {
                await FailAsync(name, ip, "the firmware URL is not a valid http/https URL — the push was refused.", rollout, controlId);
                return;
            }
            if (target.Length == 0)
            {
                await FailAsync(name, ip, "no target firmware version was supplied — the push was refused.", rollout, controlId);
                return;
            }
            if (!string.IsNullOrWhiteSpace(request.FirmwareSha256) && !IsValidSha256(request.FirmwareSha256.Trim()))
            {
                await FailAsync(name, ip, "the supplied SHA256 is not 64 hex characters — the push was refused.", rollout, controlId);
                return;
            }
            if (request.FirmwareSize is <= 0)
            {
                await FailAsync(name, ip, "the supplied firmware size is not positive — the push was refused.", rollout, controlId);
                return;
            }
            // Gate 3: live idle, read at execution time — a
            // stale dashboard page can never push onto a print.
            var live = await adapter.GetStatusAsync(ct);
            var liveState = (live.State ?? "").Trim().ToLowerInvariant();
            if (liveState != "idle")
            {
                await FailAsync(name, ip, $"printer is {liveState} — firmware is only pushed to an idle printer.", rollout, controlId);
                return;
            }
            // Gate 4: no job assigned that would auto-send the
            // moment the printer goes idle — the push would
            // race the start.
            var assigned = _assignedJobFor(name, ip);
            if (assigned is not null)
            {
                await FailAsync(name, ip, $"a job is assigned to this printer and would auto-send ({assigned}) — move or hold the job first, then push.", rollout, controlId);
                return;
            }
            // Gate 5: eligibility from the LIVE version string.
            // Stock U1s (no "paxx" anywhere) and unreadable
            // versions are refused, never guessed.
            var (sw, _, cfg) = await adapter.QueryU1FirmwareAsync(ct);
            var (known, isPaxx) = ClassifyFirmware(sw, cfg);
            if (!known)
            {
                await FailAsync(name, ip, "could not read the printer's firmware version — the printer may be offline.", rollout, controlId);
                return;
            }
            if (!isPaxx)
            {
                await FailAsync(name, ip, "not eligible — stock firmware, USB install only.", rollout, controlId);
                return;
            }
            // Gate 6: compatibility, re-verified at execution
            // time (2026.1206.1810-firmware-compat-gate) — the
            // bridge never trusts the dashboard's word alone
            // on compatibility. The target model must be the
            // one a push supports (snapmaker-u1); the channel
            // must be a known release channel; and the
            // firmware file's OWN name (from the release-host
            // URL) must parse as a Paxx U1 asset and agree
            // with the control on profile + version. A file
            // whose name disagrees with the control is a
            // different build wearing this target's label.
            // Unknown = refuse.
            var model = (request.FirmwareModel ?? "").Trim();
            if (model.Length == 0)
            {
                await FailAsync(name, ip, "no target printer model was supplied — the push was refused.", rollout, controlId);
                return;
            }
            if (model != "snapmaker-u1")
            {
                await FailAsync(name, ip, $"the target printer model is '{model}' — a firmware push only supports the Snapmaker U1.", rollout, controlId);
                return;
            }
            var channel = (request.FirmwareChannel ?? "").Trim().ToLowerInvariant();
            if (channel != "stable" && channel != "testing" && channel != "develop")
            {
                await FailAsync(name, ip, "no known release channel was supplied — the push was refused.", rollout, controlId);
                return;
            }
            if (!IsPaxxReleaseUrl(request.FirmwareUrl ?? ""))
            {
                await FailAsync(name, ip, "the firmware URL is not a Paxx GitHub release download — the push was refused.", rollout, controlId);
                return;
            }
            string fileName;
            try
            {
                fileName = Path.GetFileName(new Uri(request.FirmwareUrl ?? "").AbsolutePath);
            }
            catch (UriFormatException)
            {
                await FailAsync(name, ip, "the firmware URL could not be read — the push was refused.", rollout, controlId);
                return;
            }
            var profile = (request.FirmwareProfile ?? "").Trim().ToLowerInvariant();
            if (!TryParsePaxxAssetName(fileName, out var fileProfile, out var fileVersion))
            {
                await FailAsync(name, ip, $"the firmware file name '{fileName}' does not match the expected Paxx U1 release format — the push was refused.", rollout, controlId);
                return;
            }
            if (!string.Equals(fileProfile, profile, StringComparison.Ordinal))
            {
                await FailAsync(name, ip, $"the firmware file is the {fileProfile} build, but the push asks for {profile} — the push was refused.", rollout, controlId);
                return;
            }
            if (!string.Equals(fileVersion, target, StringComparison.Ordinal))
            {
                await FailAsync(name, ip, $"the firmware file is version {fileVersion}, but the push asks for {target} — the push was refused.", rollout, controlId);
                return;
            }
            // Transport: firmware-config POST first (Paxx's own
            // invocation path); SSH only when the POST endpoint
            // itself is unusable. The URL passed the gate above,
            // so it is a non-empty absolute http/https URL; the
            // ?? "" is for the compiler's flow analysis on the
            // init-only record property, not a real null path.
            var firmwareUrl = request.FirmwareUrl ?? "";
            var onPhase = (string phase) => OnPhaseAsync(name, ip, phase, target, rollout, controlId);
            var post = BuildPostTransport(adapter, request);
            var run = await post.RunAsync(firmwareUrl, request.FirmwareSize, request.FirmwareSha256, onPhase, ct);
            var transportUsed = "firmware-config POST";
            if (run.Outcome == PushOutcome.Failed && run.TransportUnavailable)
            {
                Program.Log($"[firmware-push] The firmware-config POST is unusable for '{name}' ({run.Detail}); falling back to SSH.");
                SetPushState(name, "downloading", $"the firmware-config service was unavailable ({run.Detail}); trying SSH");
                var ssh = BuildSshTransport(adapter, request);
                run = await ssh.RunAsync(firmwareUrl, request.FirmwareSize, request.FirmwareSha256, onPhase, ct);
                transportUsed = "SSH";
            }
            if (run.Outcome == PushOutcome.Failed)
            {
                await FailAsync(name, ip, $"{run.Detail} (via {transportUsed})", rollout, controlId);
                return;
            }
            // The install ran (stop token seen, or ended
            // without one — the version is the proof either
            // way). The printer is rebooting; poll Moonraker
            // until it answers again, then verify the version.
            SetPushState(name, "rebooting", $"the printer is rebooting after installing {target} (via {transportUsed})");
            await ReportAsync(ip, "firmware_rebooting", $"the printer is rebooting after installing {target} (via {transportUsed}) — waiting for it to answer again{(rollout is null ? "" : $" (rollout {rollout})")}.", rollout, controlId);
            var (verified, matched, actual) = await WaitForVersionAsync(adapter, target, ct);
            if (!verified)
            {
                await FailAsync(name, ip, actual, rollout, controlId);
                return;
            }
            var doneDetail = $"printer is back on {matched} (target {target}) via {transportUsed}.";
            if (rollout is not null)
                doneDetail += $" (rollout {rollout})";
            SetPushState(name, "done", doneDetail);
            Program.Log($"[firmware-push] Push to '{name}' done: {doneDetail}");
            await ReportAsync(ip, "firmware_done", doneDetail, rollout, controlId);
        }
        catch (OperationCanceledException)
        {
            await FailAsync(name, ip, "the push timed out — check the printer; it may still have rebooted, and the next status tick shows its live version.", rollout, controlId);
        }
        catch (Exception ex)
        {
            await FailAsync(name, ip, $"the push failed unexpectedly: {Trim(ex.Message)}", rollout, controlId);
        }
        finally
        {
            EndPush(name);
        }
    }
}
