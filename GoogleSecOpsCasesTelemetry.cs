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
        public const string TabChanged = "TabChanged";
        public const string RangeChanged = "RangeChanged";
        public const string HourlyActivity = "HourlyActivity";
        public const string ChartFilter = "ChartFilter";
    }

    /// <summary>Log event IDs and names. Constants so they can be used in [LoggerMessage] attributes.</summary>
    public static class Events
    {
        public const int CasesLoadedId = 7201;
        public const string CasesLoaded = "GoogleSecOpsCases.CasesLoaded";

        public const int CasesLoadFailedId = 7202;
        public const string CasesLoadFailed = "GoogleSecOpsCases.CasesLoadFailed";

        public const int RefreshSkippedId = 7203;
        public const string RefreshSkipped = "GoogleSecOpsCases.RefreshSkipped";
    }
}
