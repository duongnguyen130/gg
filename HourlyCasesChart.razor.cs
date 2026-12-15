using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using WebApp.Data.GoogleSecOpsCases;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

public sealed record HourBucket(DateTimeOffset Start, int Open, int Closed)
{
    public int Total => Open + Closed;
}

/// <summary>A block of whole hours picked on the chart. End is exclusive.</summary>
public sealed record HourWindow(DateTimeOffset Start, DateTimeOffset End)
{
    public bool Contains(DateTimeOffset? createdAt) => createdAt >= Start && createdAt < End;

    public string Label => Start.Date == End.AddTicks(-1).Date
        ? string.Create(CultureInfo.InvariantCulture, $"{Start:MMM d, HH:mm}–{End:HH:mm}")
        : string.Create(CultureInfo.InvariantCulture, $"{Start:MMM d, HH:mm} – {End:MMM d, HH:mm}");
}

public partial class HourlyCasesChart
{
    private static readonly int[] NiceStepMultipliers = [1, 2, 5, 10];

    [Parameter] public IReadOnlyList<HourBucket> Buckets { get; set; } = [];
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

    private static string Subtitle => "Last 24 hours";

    private string AriaSummary => string.Create(CultureInfo.InvariantCulture,
        $"Column chart of cases created per hour over the last 24 hours. {Buckets.Sum(b => b.Total)} cases in total, peak of {Peak}.");

    private void ToggleView() => _showTable = !_showTable;

    // Index range of the selected window among the current buckets; null when it has scrolled out of the 24 hours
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
                if (Buckets[i].Start.AddHours(1) == Selected.End)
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

        await OnSelect.InvokeAsync(new HourWindow(Buckets[first].Start, Buckets[last].Start.AddHours(1)));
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

    // Buckets are local-time hours ending with the current hour
    public static IReadOnlyList<HourBucket> Build(IEnumerable<SecOpsCase> openCases, IEnumerable<SecOpsCase> closedCases, DateTimeOffset now)
    {
        var local = now.ToLocalTime();
        var currentHour = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset);
        var firstHour = currentHour.AddHours(-23);

        var open = new int[24];
        var closed = new int[24];
        Count(openCases, open);
        Count(closedCases, closed);

        return Enumerable.Range(0, 24)
            .Select(i => new HourBucket(firstHour.AddHours(i), open[i], closed[i]))
            .ToArray();

        void Count(IEnumerable<SecOpsCase> cases, int[] counts)
        {
            foreach (var created in cases.Select(c => c.CreatedAt).OfType<DateTimeOffset>())
            {
                var index = (int)Math.Floor((created - firstHour).TotalHours);
                if (index is >= 0 and < 24)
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

    private static string HourLabel(HourBucket bucket) =>
        bucket.Start.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string HourRange(HourBucket bucket) =>
        string.Create(CultureInfo.InvariantCulture, $"{bucket.Start:MMM d, HH:mm}–{bucket.Start.AddHours(1):HH:mm}");

    private static string BucketAria(HourBucket bucket) =>
        string.Create(CultureInfo.InvariantCulture, $"{HourRange(bucket)}: {bucket.Total} cases, {bucket.Open} open, {bucket.Closed} closed");

    private string? TipEdgeClass(int index) => index switch
    {
        < 3 => "slot--left",
        _ when index >= Buckets.Count - 3 => "slot--right",
        _ => null
    };
}
