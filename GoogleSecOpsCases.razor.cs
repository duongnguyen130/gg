using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using MudBlazor;
using WebApp.Data.GoogleSecOpsCases;
using Telemetry = WebApp.Data.GoogleSecOpsCases.GoogleSecOpsCasesTelemetry;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

public partial class GoogleSecOpsCases : IAsyncDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(30);
    private const int PageSize = 100;
    private const string CaseUrlTemplate = "https://caftb-secops.backstory.chronicle.security/cases/{0}/overview";

    [Inject] private IGoogleSecOpsClient SecOpsClient { get; set; } = default!;
    [Inject] private ILogger<GoogleSecOpsCases> Logger { get; set; } = default!;

    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private PeriodicTimer? _timer;

    private IReadOnlyList<SecOpsCase> _cases = [];
    private bool _loading = true;
    private string? _error;
    private DateTimeOffset? _lastUpdated;

    private string StatusText => _lastUpdated switch
    {
        null when _error is not null => "Not loaded · Retrying every minute",
        null => "Loading…",
        var updated => $"{_cases.Count} open cases · Updated {updated.Value.ToLocalTime():HH:mm:ss} · Refreshes every minute"
    };

    // Started after first render so prerendering doesn't call the API twice
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }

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
                await LoadAsync(Telemetry.Triggers.AutoRefresh);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Task RefreshNowAsync() => LoadAsync(Telemetry.Triggers.ManualRefresh);

    private async Task LoadAsync(string trigger)
    {
        if (!await _loadGate.WaitAsync(0))
        {
            LogRefreshSkipped(Logger, trigger, Telemetry.PageArea);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            _loading = true;
            await InvokeAsync(StateHasChanged);

            _cases = await SecOpsClient.GetOpenCasesAsync(Lookback, PageSize, _cts.Token);
            _lastUpdated = DateTimeOffset.Now;
            _error = null;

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

    private static Color PriorityColor(string priority) => priority switch
    {
        "Critical" => Color.Error,
        "High" => Color.Warning,
        "Medium" => Color.Info,
        "Low" => Color.Success,
        _ => Color.Default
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

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _timer?.Dispose();
        _cts.Dispose();
    }
}
