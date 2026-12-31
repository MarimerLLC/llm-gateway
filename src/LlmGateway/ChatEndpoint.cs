using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace LlmGateway;

/// <summary>Checks the user's key and limits, forwards the chat request and records the tokens it used.</summary>
public sealed class ChatEndpoint(Store store, Limiter limiter, IHttpClientFactory clients, IOptions<GatewayOptions> options, TimeProvider time, ILogger<ChatEndpoint> logger)
{
    public const string HttpClientName = "upstream";

    private readonly GatewayOptions _options = options.Value;
    private readonly Limiter _arrivals = new(time);

    /// <summary>The user a request's key belongs to. Writes the refusal and returns null when there is none.</summary>
    public async Task<User?> AuthenticateAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var user = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? store.FindByKey(header["Bearer ".Length..].Trim()) : null;
        if (user is not null && !user.Disabled && !(user.Expires <= time.GetUtcNow()))
            return user;
        if (user is not null)
            logger.LogInformation("Refused {User}: the key is {State}", user.Name, user.Disabled ? "disabled" : "expired");
        context.Response.Headers.WWWAuthenticate = "Bearer";
        await ErrorAsync(context, 401, "The API key is missing, wrong, expired or disabled.", "invalid_api_key");
        return null;
    }

    public async Task ModelsAsync(HttpContext context)
    {
        if (await AuthenticateAsync(context) is null)
            return;
        await context.Response.WriteAsJsonAsync(new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray([.. _options.Models.Select(m => new JsonObject { ["id"] = m, ["object"] = "model", ["created"] = 0, ["owned_by"] = "llm-gateway" })]),
        });
    }

    public async Task CompleteAsync(HttpContext context)
    {
        // The key comes first: nobody without one gets a body read or parsed.
        if (await AuthenticateAsync(context) is not { } user)
            return;

        if (await IsOverDailyLimitAsync(context, user))
            return;

        // Bodies are read before the wait, so a slow upload doesn't hold a place others could use.
        // This limit bounds how many one user can have in memory.
        var most = user.MaxConcurrent == 0 ? 0 : user.MaxConcurrent + (_options.MaxWaitSeconds > 0 ? _options.MaxWaitingPerUser : 0);
        using var arrival = (await _arrivals.EnterAsync(user.Id, most, 0, TimeSpan.Zero, 0, CancellationToken.None)).Place;
        if (arrival is null)
        {
            await RefuseAsync(context, user, "", null);
            return;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = _options.MaxRequestMegabytes * 1024L * 1024;
        ChatRequest request;
        try
        {
            request = await ChatRequest.ReadAsync(context.Request.Body, _options, context.RequestAborted);
        }
        catch (RequestException e)
        {
            await ErrorAsync(context, e.Status, e.Message, "invalid_request_error", e.Parameter);
            return;
        }
        catch (BadHttpRequestException e)
        {
            await ErrorAsync(context, e.StatusCode, e.StatusCode == 413 ? $"The request is over {_options.MaxRequestMegabytes} MB." : "The request could not be read.", "invalid_request_error");
            return;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            return;   // the user went away before the request was complete
        }

        (IDisposable? Place, TimeSpan? Waited) entry;
        try
        {
            entry = await limiter.EnterAsync(user.Id, user.MaxConcurrent, _options.MaxConcurrentRequests,
                TimeSpan.FromSeconds(_options.MaxWaitSeconds), _options.MaxWaitingPerUser, context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            return;   // the user went away while waiting
        }
        using var place = entry.Place;
        if (place is null)
        {
            await RefuseAsync(context, user, request.Model, entry.Waited);
            return;
        }
        // The key or the day's tokens may have run out during the upload or the wait.
        if (await AuthenticateAsync(context) is null || await IsOverDailyLimitAsync(context, user))
            return;
        if (context.RequestAborted.IsCancellationRequested)
            return;   // nothing was sent, so nothing was used
        var now = time.GetUtcNow();

        var tally = new Tally();
        var start = time.GetTimestamp();
        try
        {
            await ForwardAsync(context, request, tally);
        }
        catch (Exception e) when (context.RequestAborted.IsCancellationRequested && e is OperationCanceledException or IOException or HttpRequestException)
        {
            tally.Status = tally.Counted ? "ok" : "cancelled";
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            // The exception's text can name the model server's address, so it stays in the log.
            logger.LogWarning("The model server failed: {Message}", e.Message);
            if (context.Response.HasStarted)
                context.Abort();   // a cut connection, so a partial reply can't pass for a whole one
            else
                await ErrorAsync(context, 502, "The model server is not available.", "upstream_error");
        }
        finally
        {
            Record(user, request, tally, now, time.GetElapsedTime(start), entry.Waited ?? TimeSpan.Zero);
        }
    }

    /// <summary>Writes the refusal and returns true when the user has no tokens left today.</summary>
    private async Task<bool> IsOverDailyLimitAsync(HttpContext context, User user)
    {
        var now = time.GetUtcNow();
        var midnight = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        if (user.DailyTokens <= 0 || store.TokensSince(user.Id, midnight) < user.DailyTokens)
            return false;
        context.Response.Headers.RetryAfter = ((long)Math.Ceiling((midnight.AddDays(1) - now).TotalSeconds)).ToString();
        await ErrorAsync(context, 429, $"You have used your {user.DailyTokens:N0} tokens for today. The count starts again at midnight UTC.", "insufficient_quota");
        return true;
    }

    private async Task RefuseAsync(HttpContext context, User user, string model, TimeSpan? waited)
    {
        // Only those that waited are recorded. There can't be many, while a runaway script could be refused at once thousands of times.
        if (waited is { } wait)
        {
            logger.LogInformation("Refused {User}: no place came free in {Seconds:F1} s", user.Name, wait.TotalSeconds);
            Save(user, new(user.Id, time.GetUtcNow(), TimeSpan.Zero, model, 0, 0, 0, false, "timeout", wait));
        }
        else
        {
            logger.LogInformation("Refused {User}: too many requests at once", user.Name);
        }
        context.Response.Headers.RetryAfter = "2";
        await ErrorAsync(context, 429, "Too many requests at once, either yours or everyone's together. Try again shortly.", "rate_limit_exceeded");
    }

    private async Task ForwardAsync(HttpContext context, ChatRequest request, Tally tally)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{_options.UpstreamUrl.TrimEnd('/')}/chat/completions")
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request.Body)) { Headers = { ContentType = new("application/json") } },
        };
        if (!string.IsNullOrWhiteSpace(_options.UpstreamApiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.UpstreamApiKey);

        using var response = await clients.CreateClient(HttpClientName).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        await using var body = await response.Content.ReadAsStreamAsync(context.RequestAborted);

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)response.StatusCode < 400)
            {
                // The gateway's own key or address is wrong. The user's key is fine, so don't say otherwise.
                logger.LogError("The model server answered {Status}; check the gateway's UpstreamUrl and UpstreamApiKey", (int)response.StatusCode);
                await ErrorAsync(context, 502, "The model server is not available.", "upstream_error");
                return;
            }
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
            await body.CopyToAsync(context.Response.Body, context.RequestAborted);
            return;
        }

        context.Response.ContentType = request.Stream ? "text/event-stream" : "application/json";
        if (request.Stream)
        {
            context.Response.Headers.CacheControl = "no-cache";
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await StreamAsync(body, context.Response.Body, request.WantsUsage, tally, context.RequestAborted);
            tally.Status = "ok";
        }
        else
        {
            using var buffer = new MemoryStream();
            await body.CopyToAsync(buffer, context.RequestAborted);
            var reply = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
            tally.Read(reply.Span);
            await context.Response.Body.WriteAsync(reply, context.RequestAborted);
            tally.Status = "ok";
        }
    }

    /// <summary>Passes server-sent events on as they arrive, reading the counts and dropping the usage event if the user didn't ask for it.</summary>
    internal static async Task StreamAsync(Stream from, Stream to, bool wantsUsage, Tally tally, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(from, Encoding.UTF8);
        var lines = new StringBuilder();
        var usageOnly = false;
        var finished = false;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length > 0)
            {
                lines.Append(line).Append('\n');
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var data = line.AsSpan(5).Trim();
                    if (data is "[DONE]")
                        finished = true;
                    else
                        usageOnly |= tally.Read(Encoding.UTF8.GetBytes(data.ToString()));
                }
                continue;
            }
            // A blank line ends the event.
            if (lines.Length > 0 && (wantsUsage || !usageOnly))
            {
                await to.WriteAsync(Encoding.UTF8.GetBytes(lines.Append('\n').ToString()), cancellationToken);
                await to.FlushAsync(cancellationToken);
            }
            lines.Clear();
            usageOnly = false;
        }
        // The last event may come without its blank line.
        if (lines.Length > 0 && (wantsUsage || !usageOnly))
            await to.WriteAsync(Encoding.UTF8.GetBytes(lines.Append('\n').ToString()), cancellationToken);
        if (!finished)
            throw new IOException("The stream ended early.");
    }

    private void Record(User user, ChatRequest request, Tally tally, DateTimeOffset started, TimeSpan duration, TimeSpan waited)
    {
        // A request the server refused or never got used nothing; one that broke off midway did.
        var estimate = !tally.Counted && (tally.Status != "error" || tally.Characters > 0);
        var usage = new UsageRecord(user.Id, started, duration, request.Model,
            estimate ? request.EstimatePromptTokens() : tally.PromptTokens, tally.CachedTokens,
            estimate ? ChatRequest.Tokens(tally.Characters) : tally.CompletionTokens, estimate, tally.Status, waited);
        Save(user, usage);
        logger.LogInformation("{User} {Model} {Status}: {Prompt} prompt ({Cached} cached), {Completion} reply{Estimated}, {Seconds:F1} s after waiting {Waited:F1} s",
            user.Name, usage.Model, usage.Status, usage.PromptTokens, usage.CachedTokens, usage.CompletionTokens, estimate ? " (estimated)" : "", duration.TotalSeconds, waited.TotalSeconds);
    }

    private void Save(User user, UsageRecord usage)
    {
        try
        {
            store.Record(usage);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not record usage for {User}", user.Name);
        }
    }

    private static Task ErrorAsync(HttpContext context, int status, string message, string code, string? parameter = null)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message, ["type"] = status == 401 ? "authentication_error" : status == 429 ? "rate_limit_error" : status >= 500 ? "server_error" : "invalid_request_error", ["param"] = parameter, ["code"] = code },
        });
    }
}

/// <summary>What one request used, as far as the replies seen so far tell.</summary>
public sealed class Tally
{
    /// <summary>An error until the reply has gone through whole.</summary>
    public string Status { get; set; } = "error";

    /// <summary>Did the model server report its counts?</summary>
    public bool Counted { get; private set; }

    public long PromptTokens { get; private set; }

    public long CachedTokens { get; private set; }

    public long CompletionTokens { get; private set; }

    /// <summary>The reply's length so far, for an estimate if the counts never come.</summary>
    public long Characters { get; private set; }

    /// <summary>Reads one reply or stream event. True when it carries only usage.</summary>
    public bool Read(ReadOnlySpan<byte> json)
    {
        JsonObject? reply;
        try
        {
            reply = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
        var choices = reply?["choices"] as JsonArray;
        foreach (var choice in choices ?? [])
        {
            if ((choice?["delta"] ?? choice?["message"]) is not JsonObject part)
                continue;
            Characters += Length(part["content"]) + Math.Max(Length(part["reasoning_content"]), Length(part["reasoning"]));
            foreach (var call in part["tool_calls"] as JsonArray ?? [])
                Characters += Length(call?["function"]?["name"]) + Length(call?["function"]?["arguments"]);
        }
        if (reply?["usage"] is not JsonObject usage)
            return false;
        Counted = true;
        PromptTokens = Number(usage["prompt_tokens"]);
        CompletionTokens = Number(usage["completion_tokens"]);
        CachedTokens = Number((usage["prompt_tokens_details"] as JsonObject)?["cached_tokens"]);
        return choices is null or { Count: 0 };
    }

    private static int Length(JsonNode? node)
    {
        try
        {
            return node is JsonValue v && v.TryGetValue<string>(out var text) ? text.Length : 0;
        }
        catch (InvalidOperationException)
        {
            return 1;   // half of a surrogate pair: a token can end inside a character
        }
    }

    private static long Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var value) ? value : 0;
}
