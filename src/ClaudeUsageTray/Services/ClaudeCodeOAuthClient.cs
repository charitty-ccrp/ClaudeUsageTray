using System.Text.Json;
using ClaudeUsageTray.App;
using ClaudeUsageTray.Models;
using ClaudeUsageTray.Utilities;

namespace ClaudeUsageTray.Services;

public sealed record OAuthCredential(string AccessToken, DateTimeOffset? ExpiresAt, string? SubscriptionType,
    DateTimeOffset? LoginExpiresAt = null);

/// <summary>
/// Reads the access token Claude Code keeps in ~/.claude/.credentials.json and calls the undocumented
/// api.anthropic.com OAuth usage endpoint. The token is read per request and never cached, copied, logged or
/// refreshed here: refreshing would rotate the refresh token and could sign Claude Code out.
/// </summary>
public sealed class ClaudeCodeOAuthClient : IUsageProvider, IDisposable
{
    public const string Host = "api.anthropic.com";
    private const string UsagePath = "/api/oauth/usage";
    private const string BetaHeader = "oauth-2025-04-20";

    private readonly string _credentialsPath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly HttpClient _http;

    public ClaudeCodeOAuthClient(string? credentialsPath = null, HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null)
    {
        _credentialsPath = credentialsPath ?? DefaultCredentialsPath;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _http = new HttpClient(handler ?? ClaudeHttp.CreateDefaultHandler())
        {
            Timeout = AppConstants.HttpTimeout,
            MaxResponseContentBufferSize = 1024 * 1024,
        };
    }

    /// <summary>Where Claude Code keeps its login: CLAUDE_CONFIG_DIR when set (as Claude Code itself does), else ~/.claude.</summary>
    public static string DefaultCredentialsPath { get; } = CredentialsPath(
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static string CredentialsPath(string? configDir, string userProfile) =>
        Path.Combine(string.IsNullOrWhiteSpace(configDir) ? Path.Combine(userProfile, ".claude") : configDir.Trim(), ".credentials.json");

    public async Task<UsageFetchResult> GetUsageAsync(CancellationToken cancellationToken)
    {
        var read = ReadCredential();
        if (read.Credential is not { } credential)
            return UsageFetchResult.Fail(read.SignedOut ? UsageErrorKind.SignedOut : UsageErrorKind.CredentialUnavailable, read.Problem!);

        // a token Claude already rejected stays rejected: wait for Claude Code to write a new one instead of asking again
        if (credential.AccessToken == _rejectedToken)
            return UsageFetchResult.Fail(UsageErrorKind.CredentialUnavailable, RejectedMessage);

        if (credential.ExpiresAt is { } expiresAt && expiresAt <= _clock())
            return UsageFetchResult.Fail(UsageErrorKind.CredentialUnavailable,
                "Claude Code's login token has expired. Use Claude Code once so it refreshes the token; this app retries automatically.");

        var raw = await ClaudeHttp.GetJsonAsync(
            _http,
            new Uri("https://" + Host + UsagePath),
            Host,
            request =>
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + credential.AccessToken);
                request.Headers.TryAddWithoutValidation("anthropic-beta", BetaHeader);
                request.Headers.TryAddWithoutValidation("User-Agent", "ClaudeUsageTray/" + AppVersion);
            },
            cancellationToken).ConfigureAwait(false);

        // A 401 here almost always means the short-lived token expired; Claude Code renews it on its own, so keep retrying.
        if (raw.Error == UsageErrorKind.Authentication)
        {
            _rejectedToken = credential.AccessToken;
            return UsageFetchResult.Fail(UsageErrorKind.CredentialUnavailable, RejectedMessage);
        }
        _rejectedToken = null;
        if (raw.Error != UsageErrorKind.None || raw.Body is null)
            return UsageFetchResult.Fail(raw.Error, raw.Message ?? "Request failed.", raw.RetryAfter);

        return ClaudeUsageClient.ParseUsage(raw.Body);
    }

    private const string RejectedMessage =
        "Claude Code's token was rejected (HTTP 401). Use Claude Code once so it refreshes the token; this app retries automatically.";

    private string? _rejectedToken;

    public Task<string?> GetPlanNameAsync(CancellationToken cancellationToken)
    {
        var subscription = ReadCredential().Credential?.SubscriptionType;
        return Task.FromResult(string.IsNullOrWhiteSpace(subscription) ? null : ClaudeUsageClient.FormatPlanName(subscription));
    }

    /// <summary>Whether the file currently holds a usable login (an access token).</summary>
    public bool HasLogin() => ReadCredential().Credential is not null;

    /// <summary>When Claude Code's login itself (its refresh token) runs out, if the file says; null when unknown or signed out.</summary>
    public DateTimeOffset? LoginExpiresAt() => ReadCredential().Credential?.LoginExpiresAt;

    private static string AppVersion =>
        typeof(ClaudeCodeOAuthClient).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    private (OAuthCredential? Credential, string? Problem, bool SignedOut) ReadCredential()
    {
        try
        {
            if (!File.Exists(_credentialsPath))
                return (null, "Claude Code login not found (~/.claude/.credentials.json). Sign in to Claude Code first.", false);

            // Claude Code may be rewriting the file while we read it, so allow shared access.
            using var stream = new FileStream(_credentialsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            if (ParseCredential(json) is { } credential) return (credential, null, false);
            return IsSignedOut(json)
                ? (null, "Claude Code signed you out (its login reached its time limit). Sign in again.", true)
                : (null, "Claude Code login file has no OAuth access token (it may use another login method).", false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Could not read Claude Code credentials: {ex.GetType().Name}");
            return (null, "Could not read the Claude Code login file.", false);
        }
    }

    /// <summary>
    /// True when Claude Code ended the login: it sets "loginEnded" (e.g. "time_limit") and blanks both tokens. No
    /// background renewal can fix that, only a new sign-in.
    /// </summary>
    public static bool IsSignedOut(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) || oauth.ValueKind != JsonValueKind.Object)
                return false;
            if (oauth.TryGetProperty("loginEnded", out var ended) && ended.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(ended.GetString()))
                return true;
            return IsBlank(oauth, "accessToken") && IsBlank(oauth, "refreshToken");
        }
        catch (JsonException)
        {
            return false;
        }

        static bool IsBlank(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetString());
    }

    /// <summary>Tolerant parse: expects { "claudeAiOauth": { accessToken, expiresAt, subscriptionType } } but also accepts the fields at the root.</summary>
    public static OAuthCredential? ParseCredential(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var container = root.TryGetProperty("claudeAiOauth", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;

            if (!container.TryGetProperty("accessToken", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String)
                return null;
            var token = tokenElement.GetString();
            if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl) || token.Any(char.IsWhiteSpace))
                return null;

            var subscription = container.TryGetProperty("subscriptionType", out var sub) && sub.ValueKind == JsonValueKind.String
                ? sub.GetString()
                : null;

            return new OAuthCredential(token, ReadEpoch(container, "expiresAt"), subscription,
                ReadEpoch(container, "refreshTokenExpiresAt"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DateTimeOffset? ReadEpoch(JsonElement container, string name)
    {
        if (!container.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt64(out var value) || value <= 0)
            return null;
        // Claude Code writes epoch milliseconds; tolerate seconds too.
        return value > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.FromUnixTimeSeconds(value);
    }

    public void Dispose() => _http.Dispose();
}
