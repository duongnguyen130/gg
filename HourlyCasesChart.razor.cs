using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using WebApp.Data.GoogleSecOpsCases;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

/// <summary>Time period shared by every chart on the page.</summary>
public enum ChartPeriod { Last24Hours, Last7Days, Last1Month }

/// <summary>One column of the cases-created chart. End is exclusive.</summary>
public sealed record HourBucket(DateTimeOffset Start, DateTimeOffset End, int Open, int Closed)
{
    public int Total => Open + Closed;
}

/// <summary>A block of whole hours picked on the chart. End is exclusive.</summary>
public sealed record HourWindow(DateTimeOffset Start, DateTimeOffset End)
{
    public bool Contains(DateTimeOffset? createdAt) => createdAt >= Start && createdAt < End;

    public string Label => FormatRange(Start, End);

    // Whole days read as "Dec 12" or "Dec 12 – Dec 14"; anything else shows the times
    internal static string FormatRange(DateTimeOffset start, DateTimeOffset end)
    {
        var lastDay = end.AddTicks(-1);
        if (start.TimeOfDay == TimeSpan.Zero && end.TimeOfDay == TimeSpan.Zero)
        {
            return start.Date == lastDay.Date
                ? start.ToString("MMM d", CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{start:MMM d} – {lastDay:MMM d}");
        }

        return start.Date == lastDay.Date
            ? string.Create(CultureInfo.InvariantCulture, $"{start:MMM d, HH:mm}–{end:HH:mm}")
            : string.Create(CultureInfo.InvariantCulture, $"{start:MMM d, HH:mm} – {end:MMM d, HH:mm}");
    }
}

public partial class HourlyCasesChart
{
    private static readonly int[] NiceStepMultipliers = [1, 2, 5, 10];

    [Parameter] public IReadOnlyList<HourBucket> Buckets { get; set; } = [];
    [Parameter] public ChartPeriod Period { get; set; } = ChartPeriod.Last24Hours;
    [Parameter] public bool Loading { get; set; }
    [Parameter] public string? Error { get; set; }
    [Parameter] public HourWindow? Selected { get; set; }
    [Parameter] public EventCallback<HourWindow?> OnSelect { get; set; }

    private bool _showTable;
    private int? _dragAnchor;
    private int? _dragEnd;

    private int Peak => Buckets.Count == 0 ? 0 : Buckets.Max(b => b.Total);
    private int PeakIndex => Buckets.ToList().FindLastIndex(b => b.Total == Peak);
    private int Step => NiceStep(Peak);
    private int AxisMax => Math.Max(Step, (int)Math.Ceiling(Peak / (double)Step) * Step);
    private IEnumerable<int> Ticks => Enumerable.Range(0, (AxisMax / Step) + 1).Select(i => i * Step);

    private string Title => Period switch
    {
        ChartPeriod.Last7Days => "Cases created per 6 hours",
        ChartPeriod.Last1Month => "Cases created per day",
        _ => "Cases created per hour"
    };

    private string Subtitle => PeriodLabel(Period);

    public static string PeriodLabel(ChartPeriod period) => period switch
    {
        ChartPeriod.Last7Days => "Last 7 days",
        ChartPeriod.Last1Month => "Last 1 month",
        _ => "Last 24 hours"
    };

    // Label every 4th to 5th column so the axis never crowds
    private bool ShowTick(int index) =>
        (index + 1) % Math.Max(1, (int)Math.Round(Buckets.Count / 6.0)) == 0 || index == Buckets.Count - 1;

    private string TickLabel(HourBucket bucket) => Period == ChartPeriod.Last24Hours
        ? bucket.Start.ToString("HH:mm", CultureInfo.InvariantCulture)
        : bucket.Start.ToString("MMM d", CultureInfo.InvariantCulture);

    private string AriaSummary => string.Create(CultureInfo.InvariantCulture,
        $"Column chart: {Title}, {Subtitle}. {Buckets.Sum(b => b.Total)} cases in total, peak of {Peak}.");

    private void ToggleView() => _showTable = !_showTable;

    // Index range of the selected window among the current buckets; null when it doesn't line up with the current columns
    private (int First, int Last)? SelectedRange
    {
        get
        {
            if (Selected is null)
            {
                return null;
            }

            var first = -1;
            var last = -1;
            for (var i = 0; i < Buckets.Count; i++)
            {
                if (Buckets[i].Start == Selected.Start)
                {
                    first = i;
                }
                if (Buckets[i].End == Selected.End)
                {
                    last = i;
                }
            }

            return first >= 0 && last >= first ? (first, last) : null;
        }
    }

    private bool IsInSelection(int index) => SelectedRange is { } range && index >= range.First && index <= range.Last;

    private string? SlotState(int index)
    {
        if (_dragAnchor is { } anchor && _dragEnd is { } end)
        {
            return index >= Math.Min(anchor, end) && index <= Math.Max(anchor, end) ? "slot--selecting" : "slot--dimmed";
        }

        return Selected is null ? null : IsInSelection(index) ? "slot--selected" : "slot--dimmed";
    }

    private string? RowState(int index) => IsInSelection(index) ? "row-pick--selected" : null;

    // Press on a column and drag across others to pick a range; Shift+click extends the current selection
    private void StartDrag(MouseEventArgs e, int index)
    {
        if (e.Button != 0)
        {
            return;
        }

        _dragAnchor = e.ShiftKey && SelectedRange is { } range
            ? (index < range.First ? range.Last : range.First)
            : index;
        _dragEnd = index;
    }

    private void ExtendDrag(int index)
    {
        if (_dragAnchor is not null)
        {
            _dragEnd = index;
        }
    }

    private async Task EndDragAsync(int index)
    {
        if (_dragAnchor is not { } anchor)
        {
            return;
        }

        _dragAnchor = null;
        _dragEnd = null;
        var first = Math.Min(anchor, index);
        var last = Math.Max(anchor, index);

        // Clicking the only selected hour again clears the filter
        if (first == last && SelectedRange == (first, last))
        {
            await OnSelect.InvokeAsync(null);
            return;
        }

        await OnSelect.InvokeAsync(new HourWindow(Buckets[first].Start, Buckets[last].End));
    }

    // Releasing the mouse outside the chart still applies the range dragged so far
    private Task FinishDragAsync() => _dragEnd is { } end ? EndDragAsync(end) : Task.CompletedTask;

    private Task SelectSingleAsync(int index)
    {
        _dragAnchor = index;
        return EndDragAsync(index);
    }

    private Task OnSlotKeyDownAsync(KeyboardEventArgs e, int index) =>
        e.Key is "Enter" or " " ? SelectSingleAsync(index) : Task.CompletedTask;

    private Task ClearAsync() => OnSelect.InvokeAsync(null);

    // Local-time columns ending with the current one: 24 x 1 hour, 28 x 6 hours (aligned to 00/06/12/18), or 30 x 1 day
    public static IReadOnlyList<HourBucket> Build(IEnumerable<SecOpsCase> openCases, IEnumerable<SecOpsCase> closedCases, DateTimeOffset now, ChartPeriod period)
    {
        var local = now.ToLocalTime();
        var (size, count, currentStart) = period switch
        {
            ChartPeriod.Last7Days => (TimeSpan.FromHours(6), 28,
                new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour - (local.Hour % 6), 0, 0, local.Offset)),
            ChartPeriod.Last1Month => (TimeSpan.FromDays(1), 30,
                new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset)),
            _ => (TimeSpan.FromHours(1), 24,
                new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset))
        };
        var firstStart = currentStart - (size * (count - 1));

        var open = new int[count];
        var closed = new int[count];
        Count(openCases, open);
        Count(closedCases, closed);

        return Enumerable.Range(0, count)
            .Select(i => new HourBucket(firstStart + (size * i), firstStart + (size * (i + 1)), open[i], closed[i]))
            .ToArray();

        void Count(IEnumerable<SecOpsCase> cases, int[] counts)
        {
            foreach (var created in cases.Select(c => c.CreatedAt).OfType<DateTimeOffset>())
            {
                var index = (int)Math.Floor((created - firstStart) / size);
                if (index >= 0 && index < count)
                {
                    counts[index]++;
                }
            }
        }
    }

    // Smallest 1/2/5 x 10^n step that fits the peak in at most 4 gridline intervals
    private static int NiceStep(int peak)
    {
        if (peak <= 4)
        {
            return 1;
        }

        var rawStep = peak / 4.0;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(rawStep)));
        return (int)NiceStepMultipliers.Select(m => m * magnitude).First(s => s >= rawStep);
    }

    private static string Pct(int value, int max) =>
        (max == 0 ? 0 : value * 100.0 / max).ToString("0.##", CultureInfo.InvariantCulture);

    private static string HourRange(HourBucket bucket) => HourWindow.FormatRange(bucket.Start, bucket.End);

    private static string BucketAria(HourBucket bucket) =>
        string.Create(CultureInfo.InvariantCulture, $"{HourRange(bucket)}: {bucket.Total} cases, {bucket.Open} open, {bucket.Closed} closed");

    private string? TipEdgeClass(int index) => index switch
    {
        < 3 => "slot--left",
        _ when index >= Buckets.Count - 3 => "slot--right",
        _ => null
    };
}
