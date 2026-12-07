// C3D Print Bridge — dashboard link builder (2026.1207.1648).
//
// The tray "Open Dashboard" item and the Configure logo click both
// open the dashboard in the default browser. The URL comes ONLY
// from the bridge's own configured DashboardBaseUrl (bridge-
// config.json — the same base the bridge already polls). There is
// NO hardcoded dashboard domain anywhere in the bridge: a bridge
// sold to another shop must open THAT shop's dashboard, never
// the vendor's. A blank/unset/invalid URL builds to null and the
// caller disables (never opens) the link instead of falling back
// to any default. Pure static: harness-tested without WinForms.

namespace C3DBridge;

public static class DashboardLink
{
    /// <summary>Build the dashboard page URL from a configured
    /// base URL, or null when the base is blank or not an
    /// http(s) URL. Trims a trailing slash; the page is always
    /// /wp-admin/admin.php?page=c3d-shipping. Never falls back
    /// to any default domain.</summary>
    public static string? BuildDashboardUrl(string? dashboardBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(dashboardBaseUrl)) return null;
        var baseUrl = dashboardBaseUrl.Trim();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        return baseUrl.TrimEnd('/') + "/wp-admin/admin.php?page=c3d-shipping";
    }

    /// <summary>Whether a dashboard link can be opened from
    /// this base URL (menu item enabled state).</summary>
    public static bool CanOpen(string? dashboardBaseUrl) => BuildDashboardUrl(dashboardBaseUrl) is not null;
}
