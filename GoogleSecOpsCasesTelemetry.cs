using Microsoft.Extensions.Logging;

namespace WebApp.Data.GoogleSecOpsCases;

/// <summary>Telemetry names for Google SecOps Cases. Keep them stable: App Health queries and dashboards depend on them.</summary>
public static class GoogleSecOpsCasesTelemetry
{
    /// <summary>The page (<c>/GoogleSecOpsCases</c>).</summary>
    public const string PageArea = "GoogleSecOpsCases";

    /// <summary>Calls from the WebApp to the Google SecOps SOAR API.</summary>
    public const string ApiArea = "GoogleSecOpsCases.Api";

    /// <summary>Dependency name for the SOAR API.</summary>
    public const string DependencyName = "Google SecOps SOAR";

    /// <summary>What started a case load.</summary>
    public static class Triggers
    {
        public const string Initial = "Initial";
        public const string AutoRefresh = "AutoRefresh";
        public const string ManualRefresh = "ManualRefresh";
    }

    /// <summary>Log event IDs for the page.</summary>
    public static class Events
    {
        public static readonly EventId CasesLoaded = new(7201, "GoogleSecOpsCases.CasesLoaded");
        public static readonly EventId CasesLoadFailed = new(7202, "GoogleSecOpsCases.CasesLoadFailed");
        public static readonly EventId RefreshSkipped = new(7203, "GoogleSecOpsCases.RefreshSkipped");
    }
}
