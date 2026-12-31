namespace LlmGateway;

/// <summary>The <c>Gateway</c> configuration section (environment: <c>Gateway__Name</c>).</summary>
public sealed class GatewayOptions
{
    /// <summary>The model server's OpenAI-compatible base address, ending in <c>/v1</c>.</summary>
    public string UpstreamUrl { get; set; } = "";

    /// <summary>The model server's own key. Users never see it.</summary>
    public string? UpstreamApiKey { get; set; }

    /// <summary>The models users may name. Anything else is refused.</summary>
    public List<string> Models { get; set; } = [];

    /// <summary>The SQLite file that holds users and usage.</summary>
    public string Database { get; set; } = "gateway.db";

    /// <summary>Requests at once over all users; 0 is no limit. Set it below the server's own limit to keep room for other clients.</summary>
    public int MaxConcurrentRequests { get; set; }

    /// <summary>How long a request over a limit waits for its turn before it's refused; 0 refuses it at once.</summary>
    public int MaxWaitSeconds { get; set; } = 15;

    /// <summary>How many of one user's requests may wait; any more are refused at once.</summary>
    public int MaxWaitingPerUser { get; set; } = 4;

    /// <summary>The most tokens one reply may have; 0 leaves it to the request and the server.</summary>
    public int MaxOutputTokens { get; set; }

    /// <summary>The largest request body. Images and PDFs arrive inside it as base64.</summary>
    public int MaxRequestMegabytes { get; set; } = 64;

    /// <summary>Usage records older than this are deleted; 0 keeps them forever.</summary>
    public int UsageRetentionDays { get; set; } = 90;

    internal string? Problem() =>
        !Uri.TryCreate(UpstreamUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ? "Gateway:UpstreamUrl must be an http or https address"
        : Models.Count == 0 || Models.Any(string.IsNullOrWhiteSpace) ? "Gateway:Models must name at least one model"
        : MaxRequestMegabytes is < 1 or > 1024 ? "Gateway:MaxRequestMegabytes must be from 1 to 1024"
        : MaxWaitSeconds is < 0 or > 3600 ? "Gateway:MaxWaitSeconds must be from 0 to 3600"
        : MaxConcurrentRequests < 0 || MaxWaitingPerUser < 0 || MaxOutputTokens < 0 || UsageRetentionDays < 0 ? "Gateway limits can't be negative"
        : null;
}
