// C3D Print Bridge — entry point.
//
// Usage:
//   C3DBridge                 Tray icon + relay loop (default on
//                             Windows; console relay on other OSes).
//   C3DBridge --configure     Open the tray Configure window
//                             directly (Windows only).
//   C3DBridge setup           Store the dashboard bridge API key
//                             (masked prompt; never echoed, never
//                             written anywhere but the restricted
//                             local key file).
//   C3DBridge setup --key K   Same, with the key as an argument
//                             (note: the key may land in shell
//                             history — prefer the prompt form).
//   C3DBridge setup --pairing-code C [--dashboard U] [--machine N] [--pin P]
//                             Pairing-code setup (fallback route):
//                             exchange a single-use dashboard code
//                             for the bridge key — no typing or
//                             pasting a key. See FirstRunProvisioning.
//                             A dashboard-prepackaged install needs
//                             none of this: bridge-setup.json is
//                             consumed automatically on first start.
//                             --pin passes the dashboard bind PIN
//                             when one is set; without it, a 401
//                             prompts for the PIN on the console.
//                             The PIN is a 6-digit code that changes
//                             every 90 seconds — a 401 re-prompts
//                             for the current code and retries, up
//                             to 3 attempts total.
//   C3DBridge --install-slicers
//                             Install / update the three slicers on
//                             demand (Bambu Studio, OrcaSlicer,
//                             Snapmaker Orca — latest official
//                             installers from GitHub, silent NSIS
//                             install; see SlicerInstaller). Prints
//                             one line per slicer and exits 0 when
//                             all three are installed or already
//                             present, 1 when any failed. Also the
//                             tray "Install Slicers" menu item and
//                             the dashboard `install_slicers` farm
//                             control run this same installer.
//   C3DBridge --self-test     Check config, key, dashboard reach,
//                             bridge endpoints, and each printer.
//   C3DBridge --discover      Probe this PC's own subnet for printer
//                             candidates (suggestions only; the
//                             config file is never edited by it —
//                             use Configure + Scan to save found
//                             printers instead).
//   C3DBridge --version       Print the version and exit.
//
// The bridge never listens on any port and never accepts inbound
// connections. It only calls out: to the dashboard (HTTPS) and to
// the printers on the LAN.

using System.Net;
using System.Windows.Forms;
using C3DBridge.Printers;

namespace C3DBridge;

public static class Program
{
    public const string Version = "2026.1214.0435-slice-profiles-silk-support-functional";

    // Single-instance, newest-wins: only one bridge runs at a time.
    // A running instance writes its version + pid to a temp file.
    // A new instance that is NEWER kills the older running process
    // and takes over; a new instance that is older or the same exits.
    // Short commands (--version, setup, --self-test, --configure,
    // --discover) skip this check entirely.
    private static System.Threading.Mutex? _singleInstanceMutex;
    private static string RunningFilePath => Path.Combine(Path.GetTempPath(), "C3DBridge-running.json");
    private static string SortableVersion(string v)
    {
        // Current format is YYYY.MMDD.BUILD (dotted,
        // zero-padded), plus a "-word" suffix naming the
        // build (e.g. "2026.1115.2146-100x150-size").
        // The suffix is NOT part of the ordering: strip it
        // first. BUG FOUND IN THE 2145 BUILD: the old code
        // split the whole suffixed string on '.' and demanded
        // every part be digits, so every suffixed version
        // sorted as "0000" — and newest-wins single-instance
        // takeover NEVER fired (a new bridge started while
        // the old one ran exited as "already running"
        // instead of taking over). The deploy procedure
        // (stop the old process first) masked it.
        // First 3 number sets only (Marlena Dec 12 2026):
        // slug and any 4th set never order versions.
        var numeric = v.Split('-')[0];
        var parts = numeric.Split('.').Take(3).ToArray();
        if (parts.Length == 3 && parts.All(x => x.Length > 0 && x.All(char.IsDigit)))
            return string.Join(".", parts.Select(x => x.PadLeft(4, '0')));
        return "0000";
    }
    private static bool IsNewer(string current, string running)
        => string.CompareOrdinal(SortableVersion(current), SortableVersion(running)) > 0;
    private static bool TryTakeSingleInstance()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            // 2026.1213.1903-owner-only-identity: Global\ mutex so a
            // SYSTEM-session copy and an Admin-session copy on
            // the same PC cannot both run and alternate stale /
            // live status pushes under one machine_id. Fall
            // back to the session-local name if Global is denied.
            System.Threading.Mutex mutex; bool createdNew;
            try { mutex = new System.Threading.Mutex(true, "Global\\C3DPrintBridgeSingleInstance", out createdNew); }
            catch { mutex = new System.Threading.Mutex(true, "C3DPrintBridgeSingleInstance", out createdNew); }
            if (createdNew)
            {
                _singleInstanceMutex = mutex;
                File.WriteAllText(RunningFilePath, System.Text.Json.JsonSerializer.Serialize(new { version = Version, pid = Environment.ProcessId }));
                return true;
            }
            mutex.Dispose();
            // Another instance holds the mutex. Read its version/pid.
            string runningVersion = "";
            int runningPid = 0;
            try
            {
                var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(RunningFilePath));
                runningVersion = doc.RootElement.GetProperty("version").GetString() ?? "";
                runningPid = doc.RootElement.GetProperty("pid").GetInt32();
            }
            catch { /* stale/missing file: fall through to pid check below */ }
            bool alive = false;
            try { if (runningPid > 0) { var proc = System.Diagnostics.Process.GetProcessById(runningPid); alive = proc.ProcessName.Contains("C3DBridge", StringComparison.OrdinalIgnoreCase); } } catch { alive = false; }
            if (!alive)
            {
                try { File.Delete(RunningFilePath); } catch { }
                continue; // stale lock, retry acquiring
            }
            if (IsNewer(Version, runningVersion))
            {
                try
                {
                    var old = System.Diagnostics.Process.GetProcessById(runningPid);
                    old.Kill();
                    old.WaitForExit(5000);
                }
                catch { }
                try { File.Delete(RunningFilePath); } catch { }
                continue; // retry acquiring, now as the newest
            }
            // Older or same: exit, do not run side by side.
            // 2026.1119.1755: NEVER show a dialog here. This
            // bridge runs headless from a scheduled task — a
            // modal MessageBox blocks the process forever on a
            // session nobody watches. That is how the 1754
            // deploy hung at startup: the installer instance
            // lingered at the same version and the new instance
            // sat behind the dialog, logging nothing after its
            // capture-ON line. Log and exit instead.
            Log($"Bridge {runningVersion} is already running (pid {runningPid}). Only the newest version runs, so this version ({Version}) will exit.");
            return false;
        }
        return false;
    }
    private static void ReleaseSingleInstance()
    {
        try
        {
            if (File.Exists(RunningFilePath))
            {
                var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(RunningFilePath));
                if (doc.RootElement.GetProperty("pid").GetInt32() == Environment.ProcessId) File.Delete(RunningFilePath);
            }
        }
        catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
    }

    private static readonly object LogLock = new();

    public static void Log(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        lock (LogLock)
        {
            // 2026.1119.1756: Console.WriteLine MUST be guarded.
            // The tray path calls FreeConsole() at startup; a
            // Console.Out that was first used while the console
            // was still attached keeps the (now invalid) handle
            // and every later WriteLine throws IOException
            // ("The handle is invalid"). That throw escaped Log
            // (only the file write was guarded) and faulted the
            // Worker task on its first log line — which is how
            // the 1754 and 1755 debug builds hung at startup:
            // the capture-ON line (logged before FreeConsole)
            // landed, then nothing, process alive, CPU frozen.
            // Logging must never crash the bridge: a dead
            // console degrades to file-only logging.
            try { Console.WriteLine(line); }
            catch { /* console gone — file log below still runs */ }
            try { File.AppendAllText(Config.LogPath, line + Environment.NewLine); }
            catch { /* logging must never crash the bridge */ }
        }
    }

    // Detach from the console in Windows Forms modes only.
    // The app is built as a console Exe so --version, setup,
    // --discover and --self-test can print to a console, but
    // that means tray/Configure mode also gets a cmd window,
    // and closing that window terminates the tray app — the
    // bug reported Oct 22, 2026. FreeConsole closes the cmd
    // window without stopping the tray process, so there is
    // no window left to close by accident. Console modes
    // return before this point and keep their console.
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    [STAThread]
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Contains("--version"))
        {
            Console.WriteLine($"C3D Print Bridge {Version}");
            return 0;
        }

        // JR UNIFIED MODULES (2026.1212.2340-jr-unified-merge): Muse Jr
        // staged previews merged onto this baseline. Pure-logic modules
        // (Roadmap/Priorities/Next10/TransportSlicingCapability/
        // ApprovedRest) + Mac/Linux host layers, capability-off and
        // proof-gated: no live dispatch/slice/transport path uses them
        // yet. These flags only report; no dashboard/printer contact.
        if (args.Contains("--unified-modules"))
        {
            Console.WriteLine("Unified modules: core dispatch/contract, MacHost, LinuxPlatform, Roadmap, Priorities, Next10, TransportSlicingCapability, ApprovedRest");
            Console.WriteLine("Capability-off/gated/proof status: staged merge, no live switch.");
            return 0;
        }
        if (args.Contains("--linux-capabilities") || args.Contains("--linux-self-test"))
        {
            Console.WriteLine($"linux host layer present version={Version} platform={System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
            Console.WriteLine("linux-self-test OK (dummy, no dashboard/printer contact)");
            return 0;
        }
        if (args.Contains("--capabilities")) return MacHost.PrintCapabilities();
        if (args.Contains("--mac-self-test")) return MacHost.MacSelfTest();

        // LOG BACKUP (2026.1128.1774-bridge-slice-service): the installer
        // runs this BEFORE stopping the bridge or replacing any
        // file, so a deploy can never truncate bridge.log or
        // remove the failed-slices folders without a verified
        // backup first. A short command like --version: no
        // config, no single-instance check, no dashboard, no
        // printer. Exit 0 = backup verified, 1 = backup failed.
        // 2026.1211.2249-backup-nonblocking: callers (updater +
        // installer) warn-and-continue on 1 - a failed evidence
        // copy must never abort/loop an update again.
        if (args.Contains("--backup-log"))
            return RunBackupLogCommand(args);

        // UPDATE SUPERVISOR (2026.1212.0758-ab-update-supervisor):
        // separate pinned process, read-only manifest pull,
        // A/B slots. Short command: no tray, no single-instance,
        // no farm work. --install-dir names the install root.
        if (args.Contains("--update-supervisor"))
        {
            var root = ArgValue(args, "--install-dir")
                ?? Directory.GetParent(Config.AppDir)?.FullName
                ?? Config.AppDir;
            return await UpdateSupervisor.RunAsync(root);
        }

        // LOG ROTATION (2026.1128.1774-bridge-slice-service): a restart
        // never truncates the log — the only log writes in this
        // codebase append — but an oversized log is rotated into
        // the backup dir on startup instead of growing forever.
        // Runs before any Log call in this process (and before
        // provisioning), and never blocks startup: a rotation
        // failure only logs and appends to the existing log.
        {
            var (rotated, rotateMessage) = BridgeLogBackup.RotateLogIfOversized(
                Config.AppDir, BridgeLogBackup.BackupRootForAppDir(Config.AppDir),
                Version, BridgeLogBackup.DefaultMaxLogBytes);
            _ = rotated;
            // PRE-DEPLOY LOG ARCHIVE (2026.1207.1648, §F.22):
            // prune old archives after a rotation, so the
            // backup folder keeps the last 5 of each kind
            // instead of growing forever.
            BridgeLogBackup.PruneOldBackups(BridgeLogBackup.BackupRootForAppDir(Config.AppDir));
            if (rotateMessage.Contains("rotated at", StringComparison.Ordinal) ||
                rotateMessage.Contains("skipped", StringComparison.Ordinal))
                Log($"[backup] {rotateMessage}");
        }

        // FIRST-RUN PROVISIONING (2026.1109): a dashboard-prepackaged
        // bridge-setup.json (key + dashboard + machine identity) is
        // consumed on first start. Skipped for --version, --discover,
        // and the setup command itself (which provisions by hand).
        if (!args.Contains("setup") && !args.Contains("--discover"))
            FirstRunProvisioning.Apply();

        if (args.Contains("--configure") && OperatingSystem.IsWindows())
        {
            try { FreeConsole(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var (loadedCfg, _) = Config.Load();
            var cfgForForm = loadedCfg ?? new BridgeConfig
            {
                // NO hardcoded dashboard URL (2026.1207.1648):
                // the buyer enters their own in the form.
                DashboardBaseUrl = "",
                BridgeName = "shop-pc",
                Printers = new(),
            };
            using var form = new ConfigureForm(cfgForForm, Config.ReadKey() is not null);
            return form.ShowDialog() == DialogResult.OK ? 0 : 1;
        }

        if (args.Contains("--discover"))
        {
            foreach (var line in await Discovery.ProbeSubnetAsync())
                Console.WriteLine(line);
            return 0;
        }

        if (args.Contains("setup"))
        {
            // PAIRING CODE (2026.1109, fallback route): exchange a
            // single-use dashboard code for the bridge key — no
            // typing or pasting. Takes precedence over the
            // masked-prompt flow below.
            var pairingIndex = Array.IndexOf(args, "--pairing-code");
            if (pairingIndex >= 0)
            {
                string? code = pairingIndex + 1 < args.Length ? args[pairingIndex + 1] : null;
                return await FirstRunProvisioning.RunPairingSetupAsync(code ?? "", ArgValue(args, "--dashboard"), ArgValue(args, "--machine"), ArgValue(args, "--pin"));
            }

            var keyIndex = Array.IndexOf(args, "--key");
            string? key = keyIndex >= 0 && keyIndex + 1 < args.Length ? args[keyIndex + 1] : null;
            if (key is null)
            {
                Console.Write("Paste the bridge API key from the dashboard settings (input hidden): ");
                key = ReadMaskedLine();
                Console.WriteLine();
            }
            if (string.IsNullOrWhiteSpace(key))
            {
                Console.WriteLine("No key entered; nothing stored.");
                return 1;
            }
            Config.StoreKey(key);
            Console.WriteLine("Bridge API key stored in the restricted local key file on this PC.");
            Console.WriteLine("It is not in the repo, not in the config file, and was not printed back.");
            // NO hardcoded dashboard URL (2026.1207.1648): a
            // manual key setup still needs the owner's own
            // dashboard URL. When the config has none, ask
            // for it now and save it; a blank answer leaves
            // setup incomplete, stated plainly — the bridge
            // will not start until the URL is set (Configure).
            var (loadedCfg, _) = Config.Load();
            if (loadedCfg is not null && string.IsNullOrWhiteSpace(loadedCfg.DashboardBaseUrl))
            {
                Console.Write("Enter your dashboard URL (e.g. https://your-shop.com): ");
                var url = FirstRunProvisioning.NormalizeDashboardUrl(Console.ReadLine());
                if (url is null)
                {
                    Console.WriteLine("No dashboard URL set — the bridge will not start until one is set. Run C3DBridge --configure and enter your dashboard URL.");
                }
                else
                {
                    Config.Save(loadedCfg with { DashboardBaseUrl = url });
                    Console.WriteLine($"Dashboard URL saved ({url}).");
                }
            }
            return 0;
        }

        // 2026.1211.1540-bridge-updates-dashboard: surface a
        // leftover update marker at startup; the notifier
        // reports its outcome to the dashboard on the first
        // status cycle (succeeded when this running version
        // is the marker's target, failed/rolled_back when the
        // marker says so).
        BridgeUpdateNotifier.LogPendingMarkerOnStartup();

        var (cfg, error) = Config.Load();
        if (cfg is null)
        {
            // Tray mode still opens: the user can fix the config
            // from Configure instead of editing JSON by hand. The
            // tray context itself logs this and keeps running.
            if (args.Length == 0 && OperatingSystem.IsWindows())
            {
                if (!TryTakeSingleInstance()) return 0;
                try { FreeConsole(); } catch { }
                UpdateSupervisor.BridgeStartupReconcile();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApplicationContext());
                ReleaseSingleInstance();
                return 0;
            }
            Console.WriteLine($"ERROR: {error}");
            Console.WriteLine("Run the installer (see SETUP.md) to create a config file, then edit it with your printers.");
            return 1;
        }

        if (args.Contains("--self-test"))
            return await SelfTestAsync(cfg);

        if (args.Contains("--install-slicers"))
            return await InstallSlicersCommandAsync(cfg);

        if (args.Length == 0 && OperatingSystem.IsWindows())
        {
            if (!TryTakeSingleInstance()) return 0;
            try { FreeConsole(); } catch { }
            UpdateSupervisor.BridgeStartupReconcile();
            // DEBUG MODE (2026.1119.1756): a configured capture
            // window starts at bridge start, AFTER the
            // single-instance check AND after FreeConsole.
            // The order matters: the first Console.WriteLine
            // must happen AFTER the console is detached, so
            // Console.Out initialises to a null stream and
            // later writes are no-ops (the 1753 condition).
            // A write made while the console was still
            // attached binds Console.Out to the real handle,
            // which FreeConsole then invalidates — every later
            // Log threw, faulting the Worker on its first line
            // (the 1754/1755 startup hang). The window ends
            // itself when the minutes run out and is never
            // extended.
            if (cfg.DebugCaptureMinutes > 0) DebugCapture.Start(cfg.DebugCaptureMinutes);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApplicationContext());
            ReleaseSingleInstance();
            return 0;
        }

        var apiKey = Config.ReadKey();
        // STARTUP CHECK (2026.1207.1648, §F.23): validate the
        // setup in plain words before the Worker starts — a
        // missing URL/key/printers is logged as a problem to
        // fix, never a stack trace, and never a silent fail.
        // The bridge still starts (the tray Configure window
        // is the fix path); a missing dashboard URL means the
        // dashboard calls simply cannot run until it is set.
        foreach (var problem in StartupCheck.Validate(cfg, apiKey))
            Log($"STARTUP: {problem}");
        using var dashboard = new DashboardClient(cfg.DashboardBaseUrl, cfg.BridgeName, apiKey, cfg);
        var registry = new PrinterRegistry(cfg.Printers);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        // DEBUG MODE (console path, 2026.1119.1755): no
        // single-instance check runs here, so start the window
        // before the Worker.
        if (cfg.DebugCaptureMinutes > 0) DebugCapture.Start(cfg.DebugCaptureMinutes);
        UpdateSupervisor.BridgeStartupReconcile();
        Log("C3D Print Bridge starting. Press Ctrl+C to stop.");
        // PROMPT-FREE UPDATES (2026.1206.1806): one line per
        // start, so a non-elevated bridge is visible in the
        // log instead of silent — a non-elevated bridge is
        // the Dec 6 04:15 failure mode (its updates prompt
        // for UAC and wait on a tap). The 1806 installer
        // registers this task at RunLevel Highest, so an
        // 1806-installed bridge logs "elevated" here.
        Log($"Bridge process elevation: {(Updater.IsProcessElevated() ? "elevated (updates install without a UAC prompt)" : "NOT elevated — updates will ask for elevation once; reinstall with the 1806 installer to fix the task")}.");
        SleepPreventer.Prevent();
        await new Worker(cfg, registry, dashboard).RunAsync(cts.Token);
        SleepPreventer.Allow();
        Log("C3D Print Bridge stopped.");
        return 0;
    }

    /// <summary>Plain-language health check. Exit 0 means the config
    /// is valid and the dashboard host answers; printer failures
    /// are printed as FAIL lines (a printer may simply be off) and
    /// do not change the exit code — the owner reads the report.</summary>
    private static async Task<int> SelfTestAsync(BridgeConfig cfg)
    {
        var ok = true;
        Console.WriteLine($"C3D Print Bridge {Version} — self-test");
        Console.WriteLine($"Config: {Config.ConfigPath} — OK ({cfg.Printers.Count} printer(s)).");

        var key = Config.ReadKey();
        Console.WriteLine(key is null
            ? "Bridge API key: MISSING — dashboard reporting will be disabled until setup stores one (see SETUP.md)."
            : "Bridge API key: stored locally (value never printed).");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var res = await http.GetAsync(cfg.DashboardBaseUrl.TrimEnd('/') + "/wp-json/");
            Console.WriteLine($"Dashboard host: {(res.IsSuccessStatusCode ? "PASS" : $"FAIL (HTTP {(int)res.StatusCode})")} — {cfg.DashboardBaseUrl}");
            if (!res.IsSuccessStatusCode) ok = false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Dashboard host: FAIL — {ex.Message}");
            ok = false;
        }

        // The jobs endpoint distinguishes the three states that
        // matter: 404 = endpoints not installed yet (later plugin
        // update), 401 = endpoints live but key missing/rejected,
        // 200 = endpoints live and key accepted.
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get,
                cfg.DashboardBaseUrl.TrimEnd('/') + "/wp-json/c3d-shipping/v1/bridge/jobs?bridge=" + Uri.EscapeDataString(cfg.BridgeName));
            if (key is not null) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            using var res = await http.SendAsync(req);
            Console.WriteLine(res.StatusCode switch
            {
                HttpStatusCode.OK => "Bridge endpoints: PASS — dashboard accepted the key.",
                HttpStatusCode.Unauthorized => "Bridge endpoints: INSTALLED, key rejected — re-copy the key from the dashboard settings and run setup again.",
                HttpStatusCode.NotFound => "Bridge endpoints: NOT INSTALLED YET — they ship in a later plugin update. Local printer checks below still apply.",
                var s => $"Bridge endpoints: unexpected HTTP {(int)s}.",
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Bridge endpoints: could not check — {ex.Message}");
        }

        var registry = new PrinterRegistry(cfg.Printers);
        foreach (var adapter in registry.All)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var st = await adapter.GetStatusAsync(cts.Token);
                Console.WriteLine($"Printer '{st.Name}': {st.State.ToUpperInvariant()}{(string.IsNullOrEmpty(st.Detail) ? "" : " — " + st.Detail)}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Printer '{adapter.Name}': FAIL — {ex.Message}");
            }
        }

        Console.WriteLine(ok ? "Self-test done." : "Self-test done with failures above.");
        return ok ? 0 : 1;
    }

    /// <summary>INSTALL SLICERS (2026.1203.1790): the
    /// `C3DBridge.exe --install-slicers` console command —
    /// the same installer the tray menu and the dashboard
    /// `install_slicers` control run. Prints one line per
    /// slicer; exit 0 when all three are installed or
    /// already present, 1 when any failed. The dashboard
    /// key is optional here: without one the per-slicer
    /// error reports cannot reach the dashboard, but the
    /// install still runs and the console lines still say
    /// what happened.</summary>
    private static async Task<int> InstallSlicersCommandAsync(BridgeConfig cfg)
    {
        Console.WriteLine($"C3D Print Bridge {Version} — install slicers");
        var key = Config.ReadKey();
        if (key is null)
            Console.WriteLine("Bridge API key: MISSING — dashboard error reporting is off for this run (the install still proceeds).");
        using var dashboard = new DashboardClient(cfg.DashboardBaseUrl, cfg.BridgeName, key, cfg);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var errors = new ErrorReporter(dashboard);
        List<SlicerInstaller.SlicerInstallResult> results;
        try
        {
            results = await SlicerInstaller.InstallSlicersAsync(errors, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Install cancelled.");
            return 1;
        }
        var failed = 0;
        foreach (var r in results)
        {
            Console.WriteLine($"{r.Slicer}: {r.Outcome.Replace('_', ' ')} — {r.Detail}");
            if (r.Outcome == "failed") failed++;
        }
        Console.WriteLine(failed == 0
            ? "Install slicers done."
            : $"Install slicers done with {failed} failure(s) — see the lines above.");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>LOG BACKUP COMMAND (2026.1128.1774-bridge-slice-service):
    /// `C3DBridge.exe --backup-log [--backup-root DIR]` — back up
    /// bridge.log + failed-slices from this install into
    /// &lt;root&gt;\pre-&lt;version&gt;-&lt;stamp&gt;\ and verify every
    /// copied file. Returns 0 when the backup verified, 1 when it
    /// failed (nothing is replaced or deleted either way). Public
    /// so the harness can invoke the real installer path.</summary>
    public static int RunBackupLogCommand(string[] args)
    {
        var root = ArgValue(args, "--backup-root")
            ?? BridgeLogBackup.BackupRootForAppDir(Config.AppDir);
        if (!BridgeLogBackup.Backup(Config.AppDir, root, Version, out var dir, out var error))
        {
            Console.WriteLine($"Bridge log backup FAILED: {error}");
            return 1;
        }
        BridgeLogBackup.PruneOldBackups(root);
        Console.WriteLine(string.IsNullOrEmpty(error)
            ? $"Bridge log backup OK: {dir}"
            : $"Bridge log backup OK (partial): {dir} - {error}");
        return 0;
    }

    /// <summary>Value after a named argument ("--dashboard <url>"),
    /// or null when the argument is absent or last.</summary>
    private static string? ArgValue(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static string ReadMaskedLine()
    {
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && sb.Length > 0)
            {
                sb.Length--;
                Console.Write("\b \b");
            }
            else if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
                Console.Write("*");
            }
        }
        return sb.ToString();
    }
}
