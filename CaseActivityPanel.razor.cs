using System.Globalization;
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

    [Inject] private IGoogleSecOpsClient SecOpsClient { get; set; } = default!;

    [Parameter] public SecOpsCase? Case { get; set; }
    [Parameter] public string? CaseUrl { get; set; }
    [Parameter] public EventCallback OnClose { get; set; }

    // Null when the app has no auth state; comments are then posted without a name prefix
    [CascadingParameter] private Task<AuthenticationState>? AuthState { get; set; }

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
    private CancellationTokenSource? _cts;

    // Entries with no description (e.g. bare playbook steps) carry nothing to read, so they're hidden
    private IEnumerable<CaseActivity> Visible => _activities
        .Where(a => !string.IsNullOrWhiteSpace(a.Description))
        .Where(a => _showAll || a.Kind is AssignedKind or ClosedKind);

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
        try
        {
            var activities = await SecOpsClient.GetCaseActivitiesAsync(caseId, token);
            if (caseId == _loadedCaseId)
            {
                _activities = activities;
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
            var userName = AuthState is null ? null : (await AuthState).User.Identity?.Name;
            var body = string.IsNullOrWhiteSpace(userName) ? text : $"[{userName}] {text}";

            await SecOpsClient.AddCaseCommentAsync(caseId, body);
            if (caseId != _loadedCaseId)
            {
                return;
            }

            _comment = string.Empty;
            _posted = true;
            _showAll = true; // comments aren't closure/assignment entries, so switch to where they show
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

    private static string KindLabel(int kind) => kind switch
    {
        ClosedKind => "Case closed",
        AssignedKind => "Assigned",
        _ => "Activity"
    };

    private static string KindClass(int kind) => kind switch
    {
        ClosedKind => "closed",
        AssignedKind => "assigned",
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
