using System.Globalization;
using Microsoft.AspNetCore.Components;
using WebApp.Data.GoogleSecOpsCases;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

public sealed record HourBucket(DateTimeOffset Start, int Open, int Closed)
{
    public int Total => Open + Closed;
}

public partial class HourlyCasesChart
{
    private static readonly int[] NiceStepMultipliers = [1, 2, 5, 10];

    [Parameter] public IReadOnlyList<HourBucket> Buckets { get; set; } = [];
    [Parameter] public bool Loading { get; set; }
    [Parameter] public string? Error { get; set; }

    private bool _showTable;

    private int Peak => Buckets.Count == 0 ? 0 : Buckets.Max(b => b.Total);
    private int PeakIndex => Buckets.ToList().FindLastIndex(b => b.Total == Peak);
    private int AxisMax => NiceMax(Peak);
    private IEnumerable<int> Ticks => Enumerable.Range(0, 5).Select(i => AxisMax * i / 4).Distinct();

    private string Subtitle
    {
        get
        {
            if (Buckets.Count == 0)
            {
                return "Last 24 hours · open and closed";
            }

            var total = Buckets.Sum(b => b.Total);
            return Peak == 0
                ? "Last 24 hours · no new cases"
                : string.Create(CultureInfo.InvariantCulture,
                    $"Last 24 hours · {total} total · peak {Peak} at {HourLabel(Buckets[PeakIndex])}");
        }
    }

    private string AriaSummary => string.Create(CultureInfo.InvariantCulture,
        $"Column chart of cases created per hour over the last 24 hours. {Buckets.Sum(b => b.Total)} cases in total, peak of {Peak}.");

    private void ToggleView() => _showTable = !_showTable;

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

    private static int NiceMax(int peak)
    {
        if (peak <= 4)
        {
            return 4;
        }

        var rawStep = peak / 4.0;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(rawStep)));
        var step = NiceStepMultipliers.Select(m => m * magnitude).First(s => s >= rawStep);
        return (int)(Math.Ceiling(peak / step) * step);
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
