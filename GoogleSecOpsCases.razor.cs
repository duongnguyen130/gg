using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor;
using WebApp.Data.GoogleSecOpsCases;
using Telemetry = WebApp.Data.GoogleSecOpsCases.GoogleSecOpsCasesTelemetry;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

public partial class GoogleSecOpsCases : IAsyncDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OpenLookback = TimeSpan.FromDays(30);
    private static readonly TimeSpan ClosedAutoRefreshLimit = TimeSpan.FromDays(7);
    private const int OpenMaxResults = 500;
    private const int ClosedMaxResults = 1000;
    private const string CustomPresetKey = "custom";
    private const string Last24HoursPresetKey = "24h";
    private const string CaseUrlTemplate = "https://caftb-secops.backstory.chronicle.security/cases/{0}/overview";
    private const string UnassignedLabel = "Unassigned";

    private static readonly string?[] PriorityOptions = [null, "Critical", "High", "Medium", "Low", "Informative"];
    private static readonly char[] NameSeparators = [' ', '.', '_', '-'];
    private static readonly string[] PriorityOrder = ["Critical", "High", "Medium", "Low", "Informative"];

    // Validated categorical hues for the dark surface; red is left out so avatars never read as priority
    private static readonly string[] AvatarColors = ["#338ced", "#e76624", "#00a888", "#d28e05", "#e24d8b", "#0aac23", "#9887ef"];

    private static readonly RangePreset[] RangePresets =
    [
        new("12h", "Last 12 hours", new TimeRange(12, RangeUnit.Hours)),
        new(Last24HoursPresetKey, "Last 24 hours", Last24Hours),
        new("7d", "Last 7 days", new TimeRange(7, RangeUnit.Days)),
        new("1mo", "Last 1 month", new TimeRange(1, RangeUnit.Months)),
        new(CustomPresetKey, "Custom…", null)
    ];

    private static readonly TimeRange Last24Hours = new(24, RangeUnit.Hours);

    private static readonly CaseView[] Views = [CaseView.Open, CaseView.Closed, CaseView.All];

    private enum CaseView { Open, Closed, All }

    private enum RangeUnit { Hours, Days, Weeks, Months, Years }

    private readonly record struct TimeRange(int Amount, RangeUnit Unit)
    {
        public DateTimeOffset StartFrom(DateTimeOffset now) => Unit switch
        {
            RangeUnit.Hours => now.AddHours(-Amount),
            RangeUnit.Days => now.AddDays(-Amount),
            RangeUnit.Weeks => now.AddDays(-7 * Amount),
            RangeUnit.Months => now.AddMonths(-Amount),
            _ => now.AddYears(-Amount)
        };

        public string Label => string.Create(CultureInfo.InvariantCulture, $"the last {Amount} {UnitLabel(Unit, Amount != 1)}");
    }

    private sealed record RangePreset(string Key, string Label, TimeRange? Range);

    [Inject] private IGoogleSecOpsClient SecOpsClient { get; set; } = default!;
    [Inject] private ILogger<GoogleSecOpsCases> Logger { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private const string FreshnessScriptPath = "./Components/Pages/GoogleSecOpsCases/GoogleSecOpsCases.razor.js";
    private ElementReference _freshnessRef;
    private IJSObjectReference? _freshnessModule;

    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private PeriodicTimer? _timer;

    private CaseView _view = CaseView.Open;
    private IReadOnlyList<SecOpsCase> _cases = [];
    private HashSet<string> _knownIds = [];
    private HashSet<string> _newIds = [];
    private bool _hasLoaded;
    private bool _loading = true;
    private string? _error;
    private DateTimeOffset? _lastUpdated;

    private string? _search;
    private string? _priorityFilter;
    private HourWindow? _hourFilter;
    private bool _truncated;

    private IReadOnlyList<HourBucket> _hourly = [];
    private IReadOnlyList<SecOpsCase> _last24Hours = [];
    private bool _activityLoading = true;
    private string? _activityError;

    private string _rangePreset = Last24HoursPresetKey;
    private int _customAmount = 3;
    private RangeUnit _customUnit = RangeUnit.Days;
    private TimeRange _appliedRange = Last24Hours;

    private string StatusText => _lastUpdated switch
    {
        null when _error is not null => "Not loaded · Retrying every minute",
        null => "Loading…",
        var updated when AutoRefreshPaused => $"Updated {FormatRelative(updated)} · Auto-refresh is off for ranges over 7 days",
        var updated => $"Updated {FormatRelative(updated)} · Refreshes every minute"
    };

    // Read by the browser staleness check; 0 means nothing has loaded yet
    private string LastSuccessUnixMs =>
        (_lastUpdated?.ToUnixTimeMilliseconds() ?? 0).ToString(CultureInfo.InvariantCulture);

    private bool AutoRefreshPaused => !ShouldAutoRefresh();

    private string EmptyText => (_cases.Count, _view) switch
    {
        (0, CaseView.Closed) => $"No closed cases in {_appliedRange.Label}.",
        (0, CaseView.All) => $"No cases in {_appliedRange.Label}.",
        (0, _) => "No open cases.",
        _ => "No cases match your filters."
    };

    // Open shows every open case from the last 30 days; Closed and All use the time range picker
    private bool UsesTimeRange => _view != CaseView.Open;

    private string CountLabel => _view switch
    {
        CaseView.Closed => "Closed cases",
        CaseView.All => "All cases",
        _ => "Open cases"
    };

    private string SearchPlaceholder => _view switch
    {
        CaseView.Closed => "Search closed cases by ID, name or assignee",
        CaseView.All => "Search open and closed cases by ID, name or assignee",
        _ => "Search by case ID, name or assignee"
    };

    private string TimeColumnLabel => _view == CaseView.Open ? "Time Since Open" : "Time Open";

    private IEnumerable<SecOpsCase> FilteredCases
    {
        get
        {
            IEnumerable<SecOpsCase> query = _cases;

            if (_priorityFilter is not null)
            {
                query = query.Where(c => c.Priority == _priorityFilter);
            }

            if (_hourFilter is { } window)
            {
                query = query.Where(c => window.Contains(c.CreatedAt));
            }

            if (!string.IsNullOrWhiteSpace(_search))
            {
                var term = _search.Trim();
                query = query.Where(c =>
                    c.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    c.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    c.Assignee.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            return query;
        }
    }

    private IReadOnlyList<PrioritySlice> PrioritySlices
    {
        get
        {
            var slices = PriorityOrder
                .Select(p => new PrioritySlice(p, _last24Hours.Count(c => c.Priority == p), PriorityClass(p)))
                .ToList();

            var unknown = _last24Hours.Count(c => !PriorityOrder.Contains(c.Priority));
            if (unknown > 0)
            {
                slices.Add(new PrioritySlice("Unknown", unknown, PriorityClass("Unknown")));
            }

            return slices;
        }
    }

    private int UnassignedCount => _cases.Count(c => IsUnassigned(c.Assignee));

    private int CountByPriority(string priority) => _cases.Count(c => c.Priority == priority);

    private void SetPriorityFilter(string? priority) => _priorityFilter = priority;

    private void ClearHourFilter() => _hourFilter = null;

    // Donut segments count open + closed cases, so a click opens the All tab for that priority
    private async Task OnPriorityChartSelectAsync(string? priority)
    {
        _priorityFilter = priority;
        if (priority is not null)
        {
            await ShowChartCasesAsync();
        }
    }

    // Hour columns count open + closed cases, so a selection opens the All tab for that hour range
    private async Task OnHourRangeSelectAsync(HourWindow? window)
    {
        _hourFilter = window;
        if (window is not null)
        {
            await ShowChartCasesAsync();
        }
    }

    // Both charts cover the last 24 hours, so keep a longer All range the user already picked; otherwise use Last 24 hours
    private async Task ShowChartCasesAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var coversChart = _appliedRange.StartFrom(now) <= Last24Hours.StartFrom(now);
        if (_view == CaseView.All && coversChart)
        {
            return;
        }

        if (!coversChart)
        {
            _rangePreset = Last24HoursPresetKey;
        }

        await ChangeViewAsync(CaseView.All, coversChart ? _appliedRange : Last24Hours, Telemetry.Triggers.ChartFilter);
    }

    // Started after first render so prerendering doesn't call the API twice
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }

        await StartFreshnessWatchAsync();
        await LoadAsync(Telemetry.Triggers.Initial);
        _ = RunRefreshLoopAsync();
    }

    private async Task RunRefreshLoopAsync()
    {
        _timer = new PeriodicTimer(RefreshInterval);
        try
        {
            while (await _timer.WaitForNextTickAsync(_cts.Token))
            {
                if (ShouldAutoRefresh())
                {
                    await LoadAsync(Telemetry.Triggers.AutoRefresh);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Task RefreshNowAsync() => LoadAsync(Telemetry.Triggers.ManualRefresh);

    // Long closed-case ranges are historical and expensive to page through every minute
    private bool ShouldAutoRefresh()
    {
        if (!UsesTimeRange)
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        return now - _appliedRange.StartFrom(now) <= ClosedAutoRefreshLimit;
    }

    private async Task OnRangePresetChangedAsync(string key)
    {
        _rangePreset = key;
        var preset = RangePresets.First(p => p.Key == key);
        if (preset.Range is { } range)
        {
            await ApplyRangeAsync(range);
        }
    }

    private Task ApplyCustomRangeAsync() =>
        ApplyRangeAsync(new TimeRange(Math.Clamp(_customAmount, 1, 999), _customUnit));

    private Task ApplyRangeAsync(TimeRange range) =>
        ChangeViewAsync(_view, range, Telemetry.Triggers.RangeChanged);

    private Task SwitchViewAsync(CaseView view) => _view == view
        ? Task.CompletedTask
        : ChangeViewAsync(view, _appliedRange, Telemetry.Triggers.TabChanged);

    private async Task ChangeViewAsync(CaseView view, TimeRange range, string trigger)
    {
        _view = view;
        _appliedRange = range;
        _truncated = false;
        _newIds = [];
        _error = null;

        // The charts already hold the last 24 hours of open + closed cases, so show those while the fresh load runs
        if (view == CaseView.All && range == Last24Hours && _last24Hours.Count > 0)
        {
            _cases = _last24Hours.OrderByDescending(c => c.CreatedAt).ToArray();
            _knownIds = _cases.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            _hasLoaded = true;
        }
        else
        {
            _cases = [];
            _knownIds = [];
            _hasLoaded = false;
            _lastUpdated = null;
        }

        await LoadAsync(trigger, waitForRunningLoad: true);
    }

    private async Task LoadAsync(string trigger, bool waitForRunningLoad = false)
    {
        if (waitForRunningLoad)
        {
            await _loadGate.WaitAsync(_cts.Token);
        }
        else if (!await _loadGate.WaitAsync(0))
        {
            LogRefreshSkipped(Logger, trigger, Telemetry.PageArea);
            return;
        }

        var view = _view;
        var range = _appliedRange;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            _loading = true;
            await InvokeAsync(StateHasChanged);

            var now = DateTimeOffset.UtcNow;
            var createdAfter = view == CaseView.Open ? now - OpenLookback : range.StartFrom(now);
            var (cases, truncated) = await FetchCasesAsync(view, createdAfter);

            // The user switched tabs or ranges while this request was running
            if (view != _view || range != _appliedRange)
            {
                return;
            }

            _truncated = truncated;

            TrackNewCases(cases);
            _cases = cases;
            _lastUpdated = DateTimeOffset.Now;
            _error = null;
            _hasLoaded = true;

            await LoadHourlyActivityAsync(cases, view, range, now);

            var caseCount = _cases.Count;
            var durationMs = stopwatch.ElapsedMilliseconds;
            LogCasesLoaded(Logger, caseCount, Telemetry.DependencyName, durationMs, trigger, Telemetry.PageArea);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // Keep the last good results on screen
            var durationMs = stopwatch.ElapsedMilliseconds;
            LogCasesLoadFailed(Logger, ex, Telemetry.DependencyName, durationMs, trigger, Telemetry.PageArea);
            _error = ex.Message;
        }
        finally
        {
            _loading = false;
            _loadGate.Release();
        }

        await InvokeAsync(StateHasChanged);
    }

    // All runs the open and closed searches one after the other, because the API key lookup may share a scoped DbContext
    private async Task<(IReadOnlyList<SecOpsCase> Cases, bool Truncated)> FetchCasesAsync(CaseView view, DateTimeOffset createdAfter)
    {
        if (view != CaseView.All)
        {
            var closed = view == CaseView.Closed;
            var maxResults = closed ? ClosedMaxResults : OpenMaxResults;
            var single = await SecOpsClient.GetCasesAsync(closed, createdAfter, maxResults, _cts.Token);
            return (single, single.Count >= maxResults);
        }

        var openCases = await SecOpsClient.GetCasesAsync(false, createdAfter, ClosedMaxResults, _cts.Token);
        var closedCases = await SecOpsClient.GetCasesAsync(true, createdAfter, ClosedMaxResults, _cts.Token);
        var merged = openCases.Concat(closedCases)
            .DistinctBy(c => c.Id, StringComparer.Ordinal)
            .OrderByDescending(c => c.CreatedAt)
            .ToArray();

        return (merged, openCases.Count >= ClosedMaxResults || closedCases.Count >= ClosedMaxResults);
    }

    // Both charts always cover open + closed cases created in the last 24 hours, whichever tab is showing.
    // When the table already holds that data, it's reused instead of calling the API again.
    private async Task LoadHourlyActivityAsync(IReadOnlyList<SecOpsCase> loaded, CaseView view, TimeRange range, DateTimeOffset now)
    {
        var since = now.AddHours(-24);
        var isLast24Hours = range == Last24Hours;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            IEnumerable<SecOpsCase> open = (view, isLast24Hours) switch
            {
                (CaseView.Open, _) => loaded,
                (CaseView.All, true) => loaded.Where(c => !c.IsClosed),
                _ => await SecOpsClient.GetCasesAsync(false, since, ClosedMaxResults, _cts.Token)
            };

            IEnumerable<SecOpsCase> closed = (view, isLast24Hours) switch
            {
                (CaseView.Closed, true) => loaded,
                (CaseView.All, true) => loaded.Where(c => c.IsClosed),
                _ => await SecOpsClient.GetCasesAsync(true, since, ClosedMaxResults, _cts.Token)
            };

            _hourly = HourlyCasesChart.Build(open, closed, now);
            _last24Hours = open.Concat(closed)
                .Where(c => c.CreatedAt >= since)
                .DistinctBy(c => c.Id, StringComparer.Ordinal)
                .ToArray();
            _activityError = null;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var durationMs = stopwatch.ElapsedMilliseconds;
            LogCasesLoadFailed(Logger, ex, Telemetry.DependencyName, durationMs, Telemetry.Triggers.HourlyActivity, Telemetry.PageArea);
            _activityError = ex.Message;
        }
        finally
        {
            _activityLoading = false;
        }
    }

    // Cases that appear after the first load get a NEW badge until the next refresh
    private void TrackNewCases(IReadOnlyList<SecOpsCase> cases)
    {
        var ids = cases.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        _newIds = _hasLoaded ? ids.Except(_knownIds).ToHashSet(StringComparer.Ordinal) : [];
        _knownIds = ids;
    }

    private string RowClass(SecOpsCase item, int rowNumber) =>
        _newIds.Contains(item.Id) ? $"case-row {PriorityClass(item.Priority)} case-row--new" : $"case-row {PriorityClass(item.Priority)}";

    [LoggerMessage(EventId = Telemetry.Events.RefreshSkippedId, EventName = Telemetry.Events.RefreshSkipped, Level = LogLevel.Debug,
        Message = "Skipped {Trigger} load in {Area}; a load is already running")]
    private static partial void LogRefreshSkipped(ILogger logger, string trigger, string area);

    [LoggerMessage(EventId = Telemetry.Events.CasesLoadedId, EventName = Telemetry.Events.CasesLoaded, Level = LogLevel.Information,
        Message = "Loaded {CaseCount} cases from {Dependency} in {DurationMs} ms ({Trigger}, {Area})")]
    private static partial void LogCasesLoaded(ILogger logger, int caseCount, string dependency, long durationMs, string trigger, string area);

    [LoggerMessage(EventId = Telemetry.Events.CasesLoadFailedId, EventName = Telemetry.Events.CasesLoadFailed, Level = LogLevel.Error,
        Message = "Failed to load cases from {Dependency} after {DurationMs} ms ({Trigger}, {Area})")]
    private static partial void LogCasesLoadFailed(ILogger logger, Exception exception, string dependency, long durationMs, string trigger, string area);

    private static string CaseUrl(string caseId) =>
        string.Format(CultureInfo.InvariantCulture, CaseUrlTemplate, Uri.EscapeDataString(caseId));

    private static string FormatCreated(DateTimeOffset? createdAt) =>
        createdAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "-";

    private static string FormatRelative(DateTimeOffset? timestamp)
    {
        if (timestamp is null)
        {
            return "-";
        }

        var elapsed = DateTimeOffset.UtcNow - timestamp.Value;
        return elapsed switch
        {
            { TotalMinutes: < 1 } => "just now",
            { TotalHours: < 1 } => string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes}m ago"),
            { TotalDays: < 1 } => string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalHours}h ago"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalDays}d ago")
        };
    }

    // Closed cases measure created -> closed; open cases measure created -> now
    private static TimeSpan TimeOpen(SecOpsCase item) => item.CreatedAt is null
        ? TimeSpan.Zero
        : (item.ClosedAt ?? DateTimeOffset.UtcNow) - item.CreatedAt.Value;

    private static string FormatTimeOpen(SecOpsCase item)
    {
        if (item.CreatedAt is null)
        {
            return "-";
        }

        var open = TimeOpen(item);
        return open switch
        {
            { TotalMinutes: < 1 } => "< 1m",
            { TotalHours: < 1 } => string.Create(CultureInfo.InvariantCulture, $"{open.Minutes}m"),
            { TotalDays: < 1 } => string.Create(CultureInfo.InvariantCulture, $"{open.Hours}h {open.Minutes}m"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{(int)open.TotalDays}d {open.Hours}h")
        };
    }

    // Aging thresholds for the Time Since Open color; closed cases stay neutral
    private static string AgeClass(SecOpsCase item) => item.IsClosed
        ? "age--closed"
        : TimeOpen(item) switch
        {
            { TotalHours: >= 72 } => "age--stale",
            { TotalHours: >= 24 } => "age--aging",
            _ => "age--fresh"
        };

    private static string FormatAlertCount(int? alertCount) =>
        alertCount?.ToString(CultureInfo.InvariantCulture) ?? "-";

    // Same name always gets the same color, like Google's account avatars. FNV-1a because string.GetHashCode changes per process
    private static string AvatarStyle(string assignee)
    {
        if (IsUnassigned(assignee))
        {
            return string.Empty;
        }

        var hash = 2166136261u;
        foreach (var ch in assignee.Trim().ToUpperInvariant())
        {
            hash = (hash ^ ch) * 16777619u;
        }

        return string.Create(CultureInfo.InvariantCulture, $"background-color: {AvatarColors[hash % (uint)AvatarColors.Length]};");
    }

    private static string UnitLabel(RangeUnit unit, bool plural) => (unit, plural) switch
    {
        (RangeUnit.Hours, false) => "hour",
        (RangeUnit.Hours, true) => "hours",
        (RangeUnit.Days, false) => "day",
        (RangeUnit.Days, true) => "days",
        (RangeUnit.Weeks, false) => "week",
        (RangeUnit.Weeks, true) => "weeks",
        (RangeUnit.Months, false) => "month",
        (RangeUnit.Months, true) => "months",
        (_, false) => "year",
        _ => "years"
    };

    private static bool IsUnassigned(string assignee) =>
        string.Equals(assignee, UnassignedLabel, StringComparison.OrdinalIgnoreCase);

    private static string Initials(string assignee)
    {
        if (IsUnassigned(assignee))
        {
            return "?";
        }

        var parts = assignee.TrimStart('@')
            .Split(NameSeparators, StringSplitOptions.RemoveEmptyEntries);

        return parts.Length switch
        {
            0 => "?",
            1 => parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant(),
            _ => string.Create(CultureInfo.InvariantCulture, $"{parts[0][0]}{parts[^1][0]}").ToUpperInvariant()
        };
    }

    private static string PriorityClass(string priority) => priority switch
    {
        "Critical" => "prio--critical",
        "High" => "prio--high",
        "Medium" => "prio--medium",
        "Low" => "prio--low",
        "Informative" => "prio--info",
        _ => "prio--unknown"
    };

    private static string ViewLabel(CaseView view) => view switch
    {
        CaseView.Closed => "Closed",
        CaseView.All => "All",
        _ => "Open"
    };

    private static string ViewIcon(CaseView view) => view switch
    {
        CaseView.Closed => Icons.Material.Outlined.Inventory2,
        CaseView.All => Icons.Material.Outlined.AllInbox,
        _ => Icons.Material.Outlined.FolderOpen
    };

    private static int PriorityRank(string priority) => priority switch
    {
        "Critical" => 5,
        "High" => 4,
        "Medium" => 3,
        "Low" => 2,
        "Informative" => 1,
        _ => 0
    };

    // The staleness check is optional, so a script failure must never break the page
    private async Task StartFreshnessWatchAsync()
    {
        try
        {
            _freshnessModule = await JS.InvokeAsync<IJSObjectReference>("import", _cts.Token, FreshnessScriptPath);
            await _freshnessModule.InvokeVoidAsync("watchFreshness", _cts.Token, _freshnessRef);
        }
        catch (JSException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_freshnessModule is not null)
        {
            try
            {
                await _freshnessModule.InvokeVoidAsync("stopWatching", _freshnessRef);
                await _freshnessModule.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // The browser is already gone, so there is nothing to clean up
            }
        }

        await _cts.CancelAsync();
        _timer?.Dispose();
        _cts.Dispose();
    }
}
