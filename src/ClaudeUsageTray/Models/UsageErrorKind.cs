namespace ClaudeUsageTray.Models;

public enum UsageErrorKind
{
    None,
    NotConfigured,
    Authentication,   // HTTP 401
    Forbidden,        // HTTP 403 (may be Cloudflare; do NOT treat as an expired credential)
    Server,           // 5xx
    InvalidResponse,  // unexpected content / JSON shape
    Network,          // DNS, connect, timeout
    CredentialUnavailable, // OAuth mode: Claude Code login missing/expired; retried automatically (it renews itself)
    RateLimited,      // HTTP 429; honours Retry-After
    SignedOut,        // OAuth mode: Claude Code ended its login ("loginEnded"); only a new sign-in helps, so no retries
}
