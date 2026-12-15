using System.Globalization;
using Microsoft.AspNetCore.Components;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

public sealed record PrioritySlice(string Priority, int Count, string CssClass);

public partial class PriorityBreakdownChart
{
    private const double Radius = 70;
    private const double SegmentGap = 2;
    private static readonly double Circumference = 2 * Math.PI * Radius;

    private sealed record Arc(PrioritySlice Slice, string DashArray, string DashOffset);

    [Parameter] public string Title { get; set; } = "Last 24 Hours Cases by Priority";
    [Parameter] public string? Caption { get; set; }
    [Parameter] public IReadOnlyList<PrioritySlice> Slices { get; set; } = [];
    [Parameter] public string? Selected { get; set; }
    [Parameter] public EventCallback<string?> OnSelect { get; set; }

    private int Total => Slices.Sum(s => s.Count);

    private PrioritySlice? SelectedSlice => Slices.FirstOrDefault(s => s.Priority == Selected);

    private string Subtitle => string.Create(CultureInfo.InvariantCulture,
        $"{(Caption is null ? null : Caption + " · ")}click a segment to filter the table");

    private string CenterValue => (SelectedSlice?.Count ?? Total).ToString(CultureInfo.InvariantCulture);

    private string CenterCaption => SelectedSlice is { } slice ? slice.Priority : Total == 1 ? "case" : "cases";

    private string AriaSummary => string.Join(", ",
        Slices.Where(s => s.Count > 0).Select(SliceTitle).Prepend(string.Create(CultureInfo.InvariantCulture, $"Donut chart of {Total} cases by priority")));

    // Each segment is a dashed stroke on the same circle; the gap leaves 2px of surface between neighbors
    private IEnumerable<Arc> Arcs
    {
        get
        {
            var visible = Slices.Where(s => s.Count > 0).ToArray();
            var gap = visible.Length > 1 ? SegmentGap : 0;
            var offset = 0.0;

            foreach (var slice in visible)
            {
                var length = slice.Count * Circumference / Total;
                var drawn = Math.Max(length - gap, 0.5);
                yield return new Arc(
                    slice,
                    string.Create(CultureInfo.InvariantCulture, $"{drawn:0.###} {Circumference - drawn:0.###}"),
                    string.Create(CultureInfo.InvariantCulture, $"{-offset:0.###}"));
                offset += length;
            }
        }
    }

    private Task Toggle(PrioritySlice slice) =>
        OnSelect.InvokeAsync(Selected == slice.Priority ? null : slice.Priority);

    private string? ArcState(PrioritySlice slice) => Selected switch
    {
        null => null,
        _ when Selected == slice.Priority => "is-selected",
        _ => "is-dimmed"
    };

    private string Percent(PrioritySlice slice) => Total == 0
        ? "0%"
        : string.Create(CultureInfo.InvariantCulture, $"{slice.Count * 100.0 / Total:0}%");

    private string SliceTitle(PrioritySlice slice) =>
        string.Create(CultureInfo.InvariantCulture, $"{slice.Priority}: {slice.Count} ({Percent(slice)})");
}
