// C3D Print Bridge — print-event toasts (2026.1207.1648).
//
// The FarmPoller monitor reports a finished/failed/
// interrupted print here; the tray app (when it is running)
// shows a Windows balloon tip (printer + file + outcome).
// The bridge itself never pops a dialog: a headless
// scheduled-task bridge has no tray, so there is nothing to
// pop — the event is also in the log either way. Static
// callbacks, same pattern as BridgeUpdateNotifier.

namespace C3DBridge;

public static class BridgePrintNotifier
{
    /// <summary>(title, text) — the tray registers this to
    /// show a balloon tip; null when no tray is running.</summary>
    public static Action<string, string>? OnPrintEvent;

    public static void PrintFinished(string printerName, string title) =>
        OnPrintEvent?.Invoke("Print finished", $"'{title}' finished on {printerName}.");

    public static void PrintFailed(string printerName, string title, string reason) =>
        OnPrintEvent?.Invoke("Print failed", $"'{title}' failed on {printerName}: {reason}");

    public static void PrintInterrupted(string printerName, string title, string reason) =>
        OnPrintEvent?.Invoke("Print interrupted", $"'{title}' on {printerName} was interrupted: {reason}");
}
