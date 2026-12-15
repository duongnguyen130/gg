using System.Globalization;
using Microsoft.AspNetCore.Components;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

public sealed record PrioritySlice(string Priority, int Count, string CssClass);

public partial class PriorityBreakdownChart
{
    [Parameter] public string Title { get; set; } = "Cases by priority";
    [Parameter] public string? Caption { get; set; }
    [Parameter] public IReadOnlyList<PrioritySlice> Slices { get; set; } = [];
    [Parameter] public string? Selected { get; set; }
    [Parameter] public EventCallback<string?> OnSelect { get; set; }

    private int Total => Slices.Sum(s => s.Count);

    // Bars scale to the largest slice so small counts stay visible
    private int MaxCount => Slices.Count == 0 ? 0 : Slices.Max(s => s.Count);

    private string Subtitle => string.Create(CultureInfo.InvariantCulture,
        $"{(Caption is null ? null : Caption + " · ")}{Total} {(Total == 1 ? "case" : "cases")} · click a bar to filter the table");

    private string Pct(int count) =>
        (MaxCount == 0 ? 0 : count * 100.0 / MaxCount).ToString("0.##", CultureInfo.InvariantCulture);

    private string SliceTitle(PrioritySlice slice) => Total == 0
        ? slice.Priority
        : string.Create(CultureInfo.InvariantCulture, $"{slice.Priority}: {slice.Count} ({slice.Count * 100.0 / Total:0}%)");
}
