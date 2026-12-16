using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using WebApp.Data.ApiKeys;

namespace WebApp.Data.GoogleSecOpsCases;

public sealed record SecOpsCase(string Id, string Title, DateTimeOffset? CreatedAt, DateTimeOffset? ClosedAt, string Assignee, string Priority, int? AlertCount)
{
    /// <summary>True when the case came back from a closed-case search.</summary>
    public bool IsClosed { get; init; }

    /// <summary>Case tags, as shown in SecOps. Empty when the case has none.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
}

/// <summary>One entry on a case wall. Kind 8 = assignment, 9 = case closed (as returned by GetWallActivitiesV2), -1 = comment.</summary>
public sealed record CaseActivity(long Id, int Kind, string Description, DateTimeOffset? CreatedAt, string? CreatorName, string? AlertIdentifier);

public interface IGoogleSecOpsClient
{
    Task<IReadOnlyList<CaseActivity>> GetCaseActivitiesAsync(string caseId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CaseActivity>> GetCaseCommentsAsync(string caseId, CancellationToken cancellationToken = default);
    Task AddCaseCommentAsync(string caseId, string comment, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SecOpsCase>> GetCasesAsync(bool closed, DateTimeOffset createdAfter, int maxResults, CancellationToken cancellationToken = default, DateTimeOffset? createdBefore = null);
    Task<T> GetAsync<T>(string path, CancellationToken cancellationToken = default);
    Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken = default);
}

public sealed class GoogleSecOpsClient : IGoogleSecOpsClient
{
    public const string ApiKeyName = "SecOps API Key";
    public const string CaseSearchPath = "api/external/v1/search/CaseSearchEverything";
    private const int SearchPageSize = 100;
    private const string UnassignedLabel = "Unassigned";
    private static readonly HashSet<string> UnassignedQueues = new(StringComparer.OrdinalIgnoreCase) { "@Tier1", "Tier1" };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly ApiKeyRepository _apiKeyRepository;

    public GoogleSecOpsClient(HttpClient httpClient, ApiKeyRepository apiKeyRepository)
    {
        _httpClient = httpClient;
        _apiKeyRepository = apiKeyRepository;
    }

    // Pages through results until a short page, a page with nothing new, or maxResults
    // createdBefore is exclusive; null means up to now
    public async Task<IReadOnlyList<SecOpsCase>> GetCasesAsync(bool closed, DateTimeOffset createdAfter, int maxResults, CancellationToken cancellationToken = default, DateTimeOffset? createdBefore = null)
    {
        var endTime = (createdBefore ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        var startTime = createdAfter.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        var results = new Dictionary<string, SecOpsCase>(StringComparer.Ordinal);

        for (var page = 0; results.Count < maxResults; page++)
        {
            var body = new
            {
                timeRangeFilter = 0,
                startTime,
                endTime,
                isCaseClosed = closed,
                requestedPage = page,
                pageSize = SearchPageSize
            };

            using var document = await PostAsync<JsonDocument>(CaseSearchPath, body, cancellationToken).ConfigureAwait(false);
            var pageCases = ParseCases(document.RootElement);

            var added = pageCases.Count(c => results.TryAdd(c.Id, c with { IsClosed = closed }));
            if (pageCases.Count < SearchPageSize || added == 0)
            {
                break;
            }
        }

        return results.Values
            .OrderByDescending(c => c.CreatedAt)
            .Take(maxResults)
            .ToArray();
    }

    public const string WallActivitiesPath = "api/external/v1/dynamic-cases/GetWallActivitiesV2/";

    // Newest first
    public async Task<IReadOnlyList<CaseActivity>> GetCaseActivitiesAsync(string caseId, CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync<JsonDocument>(WallActivitiesPath + Uri.EscapeDataString(caseId), cancellationToken).ConfigureAwait(false);
        return ParseActivities(document.RootElement);
    }

    /// <summary>Kind used for comments; they come from cases/comments rather than the wall's activity kinds.</summary>
    public const int CommentKind = -1;

    // Comments aren't part of GetWallActivitiesV2, so they're read from their own endpoint (newest first)
    public async Task<IReadOnlyList<CaseActivity>> GetCaseCommentsAsync(string caseId, CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync<JsonDocument>($"{CaseCommentsPath}?caseId={Uri.EscapeDataString(caseId)}", cancellationToken).ConfigureAwait(false);
        var array = FirstArray(document.RootElement);
        if (array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => new CaseActivity(
                Id: long.TryParse(ReadString(item, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0,
                Kind: CommentKind,
                Description: ReadText(item, "comment", "content", "text", "description") ?? string.Empty,
                CreatedAt: ReadTimestamp(item, "creationTimeUnixTimeInMs", "createTime", "creationTime"),
                CreatorName: ReadText(item, "creatorFullName", "creatorUserName", "creator", "author"),
                AlertIdentifier: ReadText(item, "alertIdentifier")))
            .OrderByDescending(a => a.CreatedAt)
            .ToArray();
    }

    private static JsonElement FirstArray(JsonElement root) =>
        root.ValueKind == JsonValueKind.Array
            ? root
            : root.ValueKind == JsonValueKind.Object
                ? root.EnumerateObject().Select(p => p.Value).FirstOrDefault(v => v.ValueKind == JsonValueKind.Array)
                : default;

    // Like ReadString, but an empty string falls through to the next name
    private static string? ReadText(JsonElement item, params string[] names) =>
        names.Select(name => ReadString(item, name)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    internal static IReadOnlyList<CaseActivity> ParseActivities(JsonElement root)
    {
        var array = root.ValueKind == JsonValueKind.Array
            ? root
            : root.ValueKind == JsonValueKind.Object
                ? root.EnumerateObject().Select(p => p.Value).FirstOrDefault(v => v.ValueKind == JsonValueKind.Array)
                : default;

        if (array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => new CaseActivity(
                Id: long.TryParse(ReadString(item, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0,
                Kind: ReadInt(item, "activityKind") ?? 0,
                Description: ReadText(item, "description", "comment") ?? string.Empty,
                CreatedAt: ReadTimestamp(item, "creationTimeUnixTimeInMs", "createTime"),
                CreatorName: ReadString(item, "creatorFullName", "creatorUserName", "creator"),
                AlertIdentifier: ReadString(item, "alertIdentifier")))
            .OrderByDescending(a => a.CreatedAt)
            .ToArray();
    }

    public const string CaseCommentsPath = "api/external/v1/cases/comments";

    // Posts a comment to the case wall. The comment is created as the API key's user in SecOps.
    // If your Swagger "POST cases/comments" model uses different field names, change them here.
    public async Task AddCaseCommentAsync(string caseId, string comment, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(caseId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            throw new InvalidOperationException($"'{caseId}' is not a numeric case id.");
        }

        var body = new Dictionary<string, object?>
        {
            ["caseId"] = id,
            ["comment"] = comment,
        };

        var token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, CaseCommentsPath);
        request.Headers.Add("AppKey", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = JsonContent.Create(body, options: JsonOptions);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Include the API's own message so a 400 (wrong field names) or 403 (key lacks permission) is readable
            var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (detail.Length > 300)
            {
                detail = detail[..300];
            }
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {detail}".Trim(), null, response.StatusCode);
        }
    }

    public Task<T> GetAsync<T>(string path, CancellationToken cancellationToken = default) =>
        SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);

    public Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken = default) =>
        SendAsync<T>(HttpMethod.Post, path, body, cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);

        using var request = new HttpRequestMessage(method, path);
        // SOAR legacy API authenticates with an "AppKey" header, not Authorization
        request.Headers.Add("AppKey", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Google SecOps request to '{path}' returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).", null, response.StatusCode);
        }

        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(content, JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Google SecOps returned an empty response for '{path}'.");
    }

    private async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        var apiKey = await _apiKeyRepository.GetByNameAsync(ApiKeyName, cancellationToken).ConfigureAwait(false);
        var token = apiKey?.SecretKey?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"The API key named '{ApiKeyName}' is missing or has no secret value.");
        }
        return token;
    }

    // Field names differ between the legacy and Chronicle APIs, so each value checks both spellings
    internal static IReadOnlyList<SecOpsCase> ParseCases(JsonElement root)
    {
        var results = root.ValueKind == JsonValueKind.Array ? root : FindProperty(root, "results");
        if (results is not { ValueKind: JsonValueKind.Array } array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Select(item => new SecOpsCase(
                Id: ReadString(item, "id", "caseId") ?? "-",
                Title: ReadString(item, "title", "name", "displayName") ?? "(untitled)",
                CreatedAt: ReadTimestamp(item, "creationTimeUnixTimeInMs", "creationTime", "createTime", "time"),
                ClosedAt: ReadTimestamp(item, "closingTimeUnixTimeInMs", "closingTime", "closeTime"),
                Assignee: NormalizeAssignee(ReadString(item, "assignedUser", "userAssigned", "assignee")),
                Priority: NormalizePriority(ReadString(item, "priority")),
                AlertCount: ReadInt(item, "alertsCount", "alertCount", "numberOfAlerts"))
            {
                Tags = ReadTags(item, "tags", "caseTags")
            })
            .OrderByDescending(c => c.CreatedAt)
            .ToArray();
    }

    // Timestamps come as Unix milliseconds in the legacy API and RFC 3339 strings in the Chronicle API
    private static DateTimeOffset? ReadTimestamp(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (FindProperty(item, name) is not { } value)
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unixMs) && unixMs > 0)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
            }

            if (value.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    // Cases still sitting in the Tier 1 queue haven't been picked up by an analyst yet
    internal static string NormalizeAssignee(string? raw)
    {
        var assignee = raw?.Trim();
        return string.IsNullOrEmpty(assignee) || UnassignedQueues.Contains(assignee) ? UnassignedLabel : assignee;
    }

    internal static string NormalizePriority(string? raw) => raw?.Trim().ToUpperInvariant().Replace("PRIORITY_", "", StringComparison.Ordinal) switch
    {
        null or "" or "UNSPECIFIED" => "Unknown",
        "-1" or "INFO" or "INFORMATIVE" => "Informative",
        "40" or "LOW" => "Low",
        "60" or "MEDIUM" => "Medium",
        "80" or "HIGH" => "High",
        "100" or "CRITICAL" => "Critical",
        var other => other
    };

    // Tags come back either as plain strings or as objects such as { "tag": "Phishing" }, depending on the API version
    private static string[] ReadTags(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (FindProperty(item, name) is not { ValueKind: JsonValueKind.Array } array)
            {
                continue;
            }

            return array.EnumerateArray()
                .Select(tag => tag.ValueKind == JsonValueKind.String
                    ? tag.GetString()
                    : ReadString(tag, "tag", "displayName", "name", "value"))
                .Select(tag => tag?.Trim())
                .Where(tag => !string.IsNullOrEmpty(tag))
                .Select(tag => tag!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        return [];
    }

    private static int? ReadInt(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (FindProperty(item, name) is { } value)
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
                {
                    return number;
                }
                if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
            }
        }
        return null;
    }

    private static string? ReadString(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (FindProperty(item, name) is { } value && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
            }
        }
        return null;
    }

    private static JsonElement? FindProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }
        return null;
    }
}
