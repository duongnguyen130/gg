using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using WebApp.Data.GoogleSecOpsCases;

namespace WebApp.Components.Pages.GoogleSecOpsCases;

// Side panel with a case's wall activity; by default only closures (kind 9) and assignments (kind 8)
public partial class CaseActivityPanel : IDisposable
{
    private const int AssignedKind = 8;
    private const int ClosedKind = 9;
    private const int CommentKind = GoogleSecOpsClient.CommentKind;

    [Inject] private IGoogleSecOpsClient SecOpsClient { get; set; } = default!;

    [Parameter] public SecOpsCase? Case { get; set; }
    [Parameter] public string? CaseUrl { get; set; }
    [Parameter] public EventCallback OnClose { get; set; }

    [Inject] private AuthenticationStateProvider AuthenticationStateProvider { get; set; } = default!;
    [Inject] private WebApp.Services.ActiveDirectoryService ActiveDirectoryService { get; set; } = default!;

    private const int MaxCommentLength = 4000;
    private string _comment = string.Empty;
    private bool _posting;
    private bool _posted;
    private string? _postError;

    private IReadOnlyList<CaseActivity> _activities = [];
    private string? _loadedCaseId;
    private bool _loading;
    private bool _showAll;
    private string? _error;
    private string? _commentsError;
    private CancellationTokenSource? _cts;

    // Entries with no description (e.g. bare playbook steps) carry nothing to read, so they're hidden
    private IEnumerable<CaseActivity> Visible => _activities
        .Where(a => !string.IsNullOrWhiteSpace(a.Description))
        .Where(a => _showAll || a.Kind is AssignedKind or ClosedKind or CommentKind);

    protected override async Task OnParametersSetAsync()
    {
        if (Case is null)
        {
            _loadedCaseId = null;
            _activities = [];
            return;
        }

        if (Case.Id != _loadedCaseId)
        {
            _loadedCaseId = Case.Id;
            _activities = [];
            _showAll = false;
            _comment = string.Empty;
            _posted = false;
            _postError = null;
            await ReloadAsync();
        }
    }

    private async Task ReloadAsync()
    {
        if (Case is null)
        {
            return;
        }

        // Cancel a load for a case the user has already clicked away from
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var caseId = Case.Id;

        _loading = true;
        _error = null;
        _commentsError = null;
        try
        {
            var wallTask = SecOpsClient.GetCaseActivitiesAsync(caseId, token);
            var commentsTask = LoadCommentsAsync(caseId, token);
            var activities = await wallTask;
            var comments = await commentsTask;
            if (caseId == _loadedCaseId)
            {
                _activities = Merge(activities, comments);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (HttpRequestException ex)
        {
            _error = ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            _error = ex.Message;
        }
        finally
        {
            if (caseId == _loadedCaseId)
            {
                _loading = false;
            }
        }
    }

    // A comments failure shouldn't hide the rest of the wall, so it's reported separately
    private async Task<IReadOnlyList<CaseActivity>> LoadCommentsAsync(string caseId, CancellationToken token)
    {
        try
        {
            return await SecOpsClient.GetCaseCommentsAsync(caseId, token);
        }
        catch (HttpRequestException ex)
        {
            _commentsError = ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            _commentsError = ex.Message;
        }
        catch (System.Text.Json.JsonException ex)
        {
            _commentsError = ex.Message;
        }
        return [];
    }

    // If the wall also carries a comment, keep one copy (same text within a minute)
    private static CaseActivity[] Merge(IReadOnlyList<CaseActivity> wall, IReadOnlyList<CaseActivity> comments)
    {
        var extra = comments.Where(c => !wall.Any(w =>
            string.Equals(w.Description.Trim(), c.Description.Trim(), StringComparison.Ordinal) &&
            (w.CreatedAt is null || c.CreatedAt is null || (w.CreatedAt.Value - c.CreatedAt.Value).Duration() < TimeSpan.FromMinutes(1))));
        return wall.Concat(extra).OrderByDescending(a => a.CreatedAt).ToArray();
    }

    private async Task OnCommentKeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && (e.CtrlKey || e.MetaKey))
        {
            await PostCommentAsync();
        }
    }

    private async Task PostCommentAsync()
    {
        var text = _comment.Trim();
        if (Case is null || _posting || text.Length == 0)
        {
            return;
        }

        var caseId = Case.Id;
        _posting = true;
        _posted = false;
        _postError = null;
        try
        {
            // SecOps records the API key's user as the author, so the dashboard user's name goes in the text
            var claimId = await GetCurrentUserClaimIdAsync();
            var userName = await GetCurrentUserDisplayNameAsync(claimId);
            var createdBy = string.IsNullOrWhiteSpace(userName) ? claimId : userName;
            var body = $"{createdBy} added comment: {text}";

            await SecOpsClient.AddCaseCommentAsync(caseId, body);
            if (caseId != _loadedCaseId)
            {
                return;
            }

            _comment = string.Empty;
            _posted = true;
            await ReloadAsync();
        }
        catch (HttpRequestException ex)
        {
            _postError = ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            _postError = ex.Message;
        }
        finally
        {
            _posting = false;
        }
    }

    // Stable account ID, e.g. FTB\account. Falls back to "unknown".
    private async Task<string> GetCurrentUserClaimIdAsync()
    {
        var authState = await AuthenticationStateProvider.GetAuthenticationStateAsync();
        var user = authState.User;
        var claimId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? user.FindFirst("sub")?.Value
            ?? user.FindFirst("oid")?.Value
            ?? user.Identity?.Name;

        return string.IsNullOrWhiteSpace(claimId) ? "unknown" : claimId.Trim();
    }

    // AD display name, falling back to the name claims. AD's "Last, First" is shown as "First Last".
    private async Task<string?> GetCurrentUserDisplayNameAsync(string claimId)
    {
        var activeDirectoryName = ResolveActiveDirectoryUserName(claimId);
        if (!string.IsNullOrWhiteSpace(activeDirectoryName))
        {
            return ToFirstLast(activeDirectoryName.Trim());
        }

        var authState = await AuthenticationStateProvider.GetAuthenticationStateAsync();
        var user = authState.User;
        var displayName = user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.Identity?.Name;

        // A plain login (FTB\\S5405) has no name to tidy, so it's left alone
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Contains('\\', StringComparison.Ordinal))
        {
            return null;
        }
        return ToFirstLast(displayName.Trim());
    }

    private string? ResolveActiveDirectoryUserName(string claimId)
    {
        if (string.IsNullOrWhiteSpace(claimId) || !OperatingSystem.IsWindows())
        {
            return null;
        }

        return ActiveDirectoryService.GetNameFromUserId(claimId);
    }

    // Names can come back as "Duong, Nguyen@FTB", "Nguyen@FTB Duong" or "Duong, Nguyen".
    // The "@FTB" tag is dropped and "Last, First" is flipped, so all of them read "Nguyen Duong".
    internal static string ToFirstLast(string name)
    {
        var cleaned = DomainTag().Replace(name, string.Empty);
        var parts = cleaned.Split(',', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var result = parts.Length == 2 ? $"{parts[1]} {parts[0]}" : cleaned;
        return MultiSpace().Replace(result, " ").Trim();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"@[^\s,]+")]
    private static partial System.Text.RegularExpressions.Regex DomainTag();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")]
    private static partial System.Text.RegularExpressions.Regex MultiSpace();

    private static string KindLabel(int kind) => kind switch
    {
        ClosedKind => "Case closed",
        AssignedKind => "Assigned",
        CommentKind => "Comment",
        _ => "Activity"
    };

    private static string KindClass(int kind) => kind switch
    {
        ClosedKind => "closed",
        AssignedKind => "assigned",
        CommentKind => "comment",
        _ => "other"
    };

    private static string FormatTime(DateTimeOffset? time) =>
        time?.ToLocalTime().ToString("MMM d, yyyy HH:mm", CultureInfo.InvariantCulture) ?? "-";

    private static string FormatExact(DateTimeOffset? time) =>
        time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) ?? string.Empty;

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
