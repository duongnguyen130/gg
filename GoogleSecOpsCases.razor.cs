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
    private const int ChartMaxResults = 2000;

    // 7-day and 1-month chart data pages through a lot of cases, so it refreshes less often than the table
    private static readonly TimeSpan LongChartRefreshInterval = TimeSpan.FromMinutes(10);
    private const string CustomPresetKey = "custom";
    private const string DatesPresetKey = "dates";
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
        new(CustomPresetKey, "Custom…", null),
        new(DatesPresetKey, "Date range…", null)
    ];

    private static readonly TimeRange Last24Hours = new(24, RangeUnit.Hours);

    private static readonly CaseView[] Views = [CaseView.Open, CaseView.OpenNonSimulated, CaseView.Closed, CaseView.All];

    // OpenNonSimulated: the Open list minus cases tagged "Simulated Case"
    private enum CaseView { Open, OpenNonSimulated, Closed, All }

    private const string SimulatedTag = "Simulated Case";

    private static bool IsOpenView(CaseView view) => view is CaseView.Open or CaseView.OpenNonSimulated;

    private static bool IsSimulated(SecOpsCase item) => item.Tags.Contains(SimulatedTag, StringComparer.OrdinalIgnoreCase);

    private enum RangeUnit { Hours, Days, Weeks, Months, Years }

    // Either relative ("last 3 days") or fixed dates (From and To set, To exclusive)
    private readonly record struct TimeRange(int Amount, RangeUnit Unit, DateTimeOffset? From = null, DateTimeOffset? To = null)
    {
        public bool IsFixed => From is not null;

        public DateTimeOffset EndAt(DateTimeOffset now) => To is { } to && to < now ? to : now;

        public static TimeRange Dates(DateTime firstDay, DateTime lastDay)
        {
            var from = LocalMidnight(firstDay);
            var to = LocalMidnight(lastDay.AddDays(1));
            return new TimeRange(0, RangeUnit.Days, from, to);
        }

        private static DateTimeOffset LocalMidnight(DateTime day) =>
            new(day.Date, TimeZoneInfo.Local.GetUtcOffset(day.Date));

        public DateTimeOffset StartFrom(DateTimeOffset now) => From ?? Unit switch
        {
            RangeUnit.Hours => now.AddHours(-Amount),
            RangeUnit.Days => now.AddDays(-Amount),
            RangeUnit.Weeks => now.AddDays(-7 * Amount),
            RangeUnit.Months => now.AddMonths(-Amount),
            _ => now.AddYears(-Amount)
        };

        public string Label => (From, To) switch
        {
            ({ } from, { } to) when from.Date == to.AddDays(-1).Date => from.ToString("MMM d, yyyy", CultureInfo.InvariantCulture),
            ({ } from, { } to) => string.Create(CultureInfo.InvariantCulture, $"{from:MMM d, yyyy} – {to.AddDays(-1):MMM d, yyyy}"),
            _ => string.Create(CultureInfo.InvariantCulture, $"the last {Amount} {UnitLabel(Unit, Amount != 1)}")
        };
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
    private bool _unassignedOnly;
    // Empty = all assignees
    private HashSet<string> _assigneeFilter = new(StringComparer.OrdinalIgnoreCase);
    private SecOpsCase? _activityCase;
    private string? _tagFilter;
    private bool _truncated;

    private IReadOnlyList<HourBucket> _hourly = [];
    private IReadOnlyList<SecOpsCase> _chartCases = [];
    private ChartPeriod _chartPeriod = ChartPeriod.Last24Hours;
    private ChartPeriod? _chartLoadedPeriod;
    private DateTimeOffset _chartLoadedAt;
    private bool _chartTruncated;
    private bool _activityLoading = true;
    private string? _activityError;

    private string _rangePreset = Last24HoursPresetKey;
    private int _customAmount = 3;
    private RangeUnit _customUnit = RangeUnit.Days;
    private TimeRange _appliedRange = Last24Hours;
    private DateRange? _pickedDates;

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
        (0, CaseView.OpenNonSimulated) => "No open cases without the Simulated Case tag.",
        (0, _) => "No open cases.",
        _ => "No cases match your filters."
    };

    // Open shows every open case from the last 30 days; Closed and All use the time range picker
    private bool UsesTimeRange => !IsOpenView(_view);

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

    private string TimeColumnLabel => IsOpenView(_view) ? "Time Since Open" : "Time Open";

    private IEnumerable<SecOpsCase> FilteredCases
    {
        get
        {
            IEnumerable<SecOpsCase> query = _cases;

            if (_priorityFilter is not null)
            {
                query = query.Where(c => c.Priority == _priorityFilter);
            }

            if (_unassignedOnly)
            {
                query = query.Where(c => IsUnassigned(c.Assignee));
            }

            if (UsesAssigneeFilter && _assigneeFilter.Count > 0)
            {
                query = query.Where(c => _assigneeFilter.Contains(c.Assignee));
            }

            if (_hourFilter is { } window)
            {
                query = query.Where(c => window.Contains(c.CreatedAt));
            }

            if (_tagFilter is { } tag)
            {
                query = query.Where(c => c.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(_search))
            {
                var term = _search.Trim();
                query = query.Where(c =>
                    c.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    c.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    c.Assignee.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    c.Tags.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase)));
            }

            return query;
        }
    }

    private IReadOnlyList<PrioritySlice> PrioritySlices
    {
        get
        {
            var slices = PriorityOrder
                .Select(p => new PrioritySlice(p, _chartCases.Count(c => c.Priority == p), PriorityClass(p)))
                .ToList();

            var unknown = _chartCases.Count(c => !PriorityOrder.Contains(c.Priority));
            if (unknown > 0)
            {
                slices.Add(new PrioritySlice("Unknown", unknown, PriorityClass("Unknown")));
            }

            return slices;
        }
    }

    // Top 10 tags across open + closed cases in the chart period; a case counts once per tag
    private IReadOnlyList<TagCount> TopTags => _chartCases
        .SelectMany(c => c.Tags.Distinct(StringComparer.OrdinalIgnoreCase))
        .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
        .Select(g => new TagCount(g.First(), g.Count()))
        .OrderByDescending(t => t.Count)
        .ThenBy(t => t.Tag, StringComparer.OrdinalIgnoreCase)
        .Take(10)
        .ToArray();

    private int UnassignedCount => _cases.Count(c => IsUnassigned(c.Assignee));

    private int CountByPriority(string priority) => _cases.Count(c => c.Priority == priority);

    private void SetPriorityFilter(string? priority) => _priorityFilter = priority;

    private void ClearHourFilter() => _hourFilter = null;

    private void OpenActivity(SecOpsCase item) => _activityCase = item;

    private void CloseActivity() => _activityCase = null;

    // Unassigned combines with a priority filter, e.g. High + Unassigned
    // Assignee dropdown is on the Closed and All tabs
    private bool UsesAssigneeFilter => _view is CaseView.Closed or CaseView.All;

    private void SetAssigneeFilter(IEnumerable<string?>? assignees) =>
        _assigneeFilter = new HashSet<string>((assignees ?? []).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    // One name is shown as is; more than one as "3 assignees".
    // Takes IEnumerable so it fits both MudBlazor signatures (List<string?> in older versions, IReadOnlyList<string> in newer)
    private static string AssigneeFilterText(IEnumerable<string?> selected)
    {
        var names = selected.OfType<string>().ToList();
        return names.Count switch
        {
            0 => string.Empty,
            1 => names[0],
            _ => string.Create(CultureInfo.InvariantCulture, $"{names.Count} assignees")
        };
    }

    // Everyone with a case in the loaded range, Unassigned first, then A-Z, each with their case count
    private IEnumerable<(string Name, int Count)> AssigneeOptions
    {
        get
        {
            var options = _cases
                .GroupBy(c => c.Assignee, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.Key, Count: g.Count()))
                .ToList();

            // Keep chosen names listed even if a reload left them with no cases
            foreach (var chosen in _assigneeFilter)
            {
                if (!options.Exists(o => string.Equals(o.Name, chosen, StringComparison.OrdinalIgnoreCase)))
                {
                    options.Add((chosen, 0));
                }
            }

            return options
                .OrderBy(o => IsUnassigned(o.Name) ? 0 : 1)
                .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase);
        }
    }

    private void ToggleUnassignedFilter() => _unassignedOnly = !_unassignedOnly;

    // The first stat card clears both card filters
    private void ClearCardFilters()
    {
        _priorityFilter = null;
        _unassignedOnly = false;
    }

    private void ClearTagFilter() => _tagFilter = null;

    // Tag bars count open + closed cases, so a click opens the All tab for that tag
    private async Task OnTagChartSelectAsync(string? tag)
    {
        _tagFilter = tag;
        if (tag is not null)
        {
            await ShowChartCasesAsync();
        }
    }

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

    private static readonly ChartPeriod[] ChartPeriods = [ChartPeriod.Last24Hours, ChartPeriod.Last7Days, ChartPeriod.Last1Month];

    private static TimeRange ChartRange(ChartPeriod period) => period switch
    {
        ChartPeriod.Last7Days => new TimeRange(7, RangeUnit.Days),
        ChartPeriod.Last1Month => new TimeRange(1, RangeUnit.Months),
        _ => Last24Hours
    };

    // Matches the table's range presets, so a chart click can select the same preset in the Time range dropdown
    private static string ChartPresetKey(ChartPeriod period) => period switch
    {
        ChartPeriod.Last7Days => "7d",
        ChartPeriod.Last1Month => "1mo",
        _ => Last24HoursPresetKey
    };

    private string ChartPeriodTitle => _chartPeriod switch
    {
        ChartPeriod.Last7Days => "Last 7 Days",
        ChartPeriod.Last1Month => "Last 1 Month",
        _ => "Last 24 Hours"
    };

    private string ChartPeriodText => _chartPeriod switch
    {
        ChartPeriod.Last7Days => "last 7 days",
        ChartPeriod.Last1Month => "last 1 month",
        _ => "last 24 hours"
    };

    // The charts cover the chart period, so keep a longer All range the user already picked; otherwise match the chart period
    private async Task ShowChartCasesAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var chartRange = ChartRange(_chartPeriod);
        var coversChart = _appliedRange.StartFrom(now) <= chartRange.StartFrom(now) && _appliedRange.EndAt(now) >= now;
        if (_view == CaseView.All && coversChart)
        {
            return;
        }

        if (!coversChart)
        {
            _rangePreset = ChartPresetKey(_chartPeriod);
        }

        await ChangeViewAsync(CaseView.All, coversChart ? _appliedRange : chartRange, Telemetry.Triggers.ChartFilter);
    }

    private async Task OnChartPeriodChangedAsync(ChartPeriod period)
    {
        if (period == _chartPeriod)
        {
            return;
        }

        _chartPeriod = period;
        _hourly = [];
        _chartCases = [];
        _activityLoading = true;
        _activityError = null;

        await _loadGate.WaitAsync(_cts.Token);
        try
        {
            await InvokeAsync(StateHasChanged);
            await LoadChartDataAsync(_hasLoaded ? _cases : null, _view, _appliedRange, DateTimeOffset.UtcNow, force: true);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            _loadGate.Release();
        }

        await InvokeAsync(StateHasChanged);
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
        // A date range that ended in the past can't gain new cases
        if (_appliedRange.IsFixed && _appliedRange.EndAt(now) < now)
        {
            return false;
        }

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

    private bool CanApplyDates => _pickedDates is { Start: not null, End: not null };

    private Task ApplyDateRangeAsync() => _pickedDates is { Start: { } first, End: { } last }
        ? ApplyRangeAsync(TimeRange.Dates(first <= last ? first : last, first <= last ? last : first))
        : Task.CompletedTask;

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
        if (view == CaseView.All && range == ChartRange(_chartPeriod) && _chartCases.Count > 0 && !_chartTruncated)
        {
            _cases = _chartCases.OrderByDescending(c => c.CreatedAt).ToArray();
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
            var createdAfter = IsOpenView(view) ? now - OpenLookback : range.StartFrom(now);
            var createdBefore = IsOpenView(view) ? (DateTimeOffset?)null : range.To;
            var (cases, truncated) = await FetchCasesAsync(view, createdAfter, createdBefore);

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

            await LoadChartDataAsync(cases, view, range, now, force: false);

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
    private async Task<(IReadOnlyList<SecOpsCase> Cases, bool Truncated)> FetchCasesAsync(CaseView view, DateTimeOffset createdAfter, DateTimeOffset? createdBefore)
    {
        if (view != CaseView.All)
        {
            var closed = view == CaseView.Closed;
            var maxResults = closed ? ClosedMaxResults : OpenMaxResults;
            var single = await SecOpsClient.GetCasesAsync(closed, createdAfter, maxResults, _cts.Token, createdBefore);
            var shown = view == CaseView.OpenNonSimulated ? single.Where(c => !IsSimulated(c)).ToArray() : single;
            return (shown, single.Count >= maxResults);
        }

        var openCases = await SecOpsClient.GetCasesAsync(false, createdAfter, ClosedMaxResults, _cts.Token, createdBefore);
        var closedCases = await SecOpsClient.GetCasesAsync(true, createdAfter, ClosedMaxResults, _cts.Token, createdBefore);
        var merged = openCases.Concat(closedCases)
            .DistinctBy(c => c.Id, StringComparer.Ordinal)
            .OrderByDescending(c => c.CreatedAt)
            .ToArray();

        return (merged, openCases.Count >= ClosedMaxResults || closedCases.Count >= ClosedMaxResults);
    }

    // All charts cover open + closed cases created in the chart period, whichever tab is showing.
    // When the table already holds that data, it's reused instead of calling the API again.
    private async Task LoadChartDataAsync(IReadOnlyList<SecOpsCase>? loaded, CaseView view, TimeRange range, DateTimeOffset now, bool force)
    {
        var period = _chartPeriod;
        if (!force && period != ChartPeriod.Last24Hours && _chartLoadedPeriod == period &&
            now - _chartLoadedAt < LongChartRefreshInterval)
        {
            // Still rebuild so the columns move along with the clock
            _hourly = HourlyCasesChart.Build(_chartCases.Where(c => !c.IsClosed), _chartCases.Where(c => c.IsClosed), now, period);
            return;
        }

        var chartRange = ChartRange(period);
        var since = chartRange.StartFrom(now);
        var sameRange = loaded is not null && range == chartRange && !_truncated;
        var openCoversChart = loaded is not null && view == CaseView.Open && since >= now - OpenLookback && !_truncated;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            IReadOnlyList<SecOpsCase> open = (view, sameRange, openCoversChart) switch
            {
                (CaseView.Open, _, true) => loaded!,
                (CaseView.All, true, _) => loaded!.Where(c => !c.IsClosed).ToArray(),
                _ => await SecOpsClient.GetCasesAsync(false, since, ChartMaxResults, _cts.Token)
            };

            IReadOnlyList<SecOpsCase> closed = (view, sameRange) switch
            {
                (CaseView.Closed, true) => loaded!,
                (CaseView.All, true) => loaded!.Where(c => c.IsClosed).ToArray(),
                _ => await SecOpsClient.GetCasesAsync(true, since, ChartMaxResults, _cts.Token)
            };

            // The user picked another chart period while this was loading
            if (period != _chartPeriod)
            {
                return;
            }

            _hourly = HourlyCasesChart.Build(open, closed, now, period);
            _chartCases = open.Concat(closed)
                .Where(c => c.CreatedAt >= since)
                .DistinctBy(c => c.Id, StringComparer.Ordinal)
                .ToArray();
            _chartTruncated = open.Count >= ChartMaxResults || closed.Count >= ChartMaxResults;
            _chartLoadedPeriod = period;
            _chartLoadedAt = now;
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
        CaseView.OpenNonSimulated => "Open (Non-Simulated)",
        _ => "Open"
    };

    private static string? ViewTooltip(CaseView view) =>
        view == CaseView.OpenNonSimulated ? "Open cases without the \"Simulated Case\" tag" : null;

    private static string ViewIcon(CaseView view) => view switch
    {
        CaseView.Closed => Icons.Material.Outlined.Inventory2,
        CaseView.All => Icons.Material.Outlined.AllInbox,
        CaseView.OpenNonSimulated => Icons.Material.Outlined.FilterAltOff,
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
