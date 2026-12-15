using System.Globalization;
using Microsoft.AspNetCore.Components;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

public sealed record TagCount(string Tag, int Count);

public partial class TopTagsChart
{
    [Parameter] public string PeriodLabel { get; set; } = "Last 24 hours";
    [Parameter] public IReadOnlyList<TagCount> Tags { get; set; } = [];
    [Parameter] public string? Selected { get; set; }
    [Parameter] public EventCallback<string?> OnSelect { get; set; }

    private int Max => Tags.Count == 0 ? 0 : Tags.Max(t => t.Count);

    private bool IsSelected(TagCount item) =>
        string.Equals(item.Tag, Selected, StringComparison.OrdinalIgnoreCase);

    private Task Toggle(TagCount item) => OnSelect.InvokeAsync(IsSelected(item) ? null : item.Tag);

    private string? RowState(TagCount item) => Selected switch
    {
        null => null,
        _ when IsSelected(item) => "is-selected",
        _ => "is-dimmed"
    };

    // Bars are scaled to the busiest tag, with a small minimum so a count of 1 is still visible
    private string BarWidth(TagCount item) =>
        (Max == 0 ? 0 : Math.Max(item.Count * 100.0 / Max, 2)).ToString("0.##", CultureInfo.InvariantCulture);

    private static string RowTitle(TagCount item) =>
        string.Create(CultureInfo.InvariantCulture, $"{item.Tag}: {item.Count} {(item.Count == 1 ? "case" : "cases")} · click to filter the table");
}
