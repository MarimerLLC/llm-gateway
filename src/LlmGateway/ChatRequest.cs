using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlmGateway;

/// <summary>
/// A user's chat request, reduced to what a user may ask for. Only known fields go on to the model
/// server: engines add their own (priorities, sessions, adapters) that would reach past one user's share.
/// </summary>
public sealed class ChatRequest
{
    private static readonly HashSet<string> Forwarded =
    [
        "model", "messages", "stream", "stream_options", "max_tokens", "max_completion_tokens",
        "temperature", "top_p", "top_k", "min_p", "seed", "stop",
        "frequency_penalty", "presence_penalty", "repetition_penalty", "logit_bias", "logprobs", "top_logprobs",
        "tools", "tool_choice", "parallel_tool_calls", "response_format",
        "reasoning_effort", "enable_thinking", "chat_template_kwargs",
    ];

    private ChatRequest(JsonObject body, string model, bool stream, bool wantsUsage) =>
        (Body, Model, Stream, WantsUsage) = (body, model, stream, wantsUsage);

    /// <summary>What to send to the model server.</summary>
    public JsonObject Body { get; }

    public string Model { get; }

    public bool Stream { get; }

    /// <summary>Did the user ask for the usage event at the end of a stream? The gateway always does.</summary>
    public bool WantsUsage { get; }

    /// <summary>Reads and checks a request. Throws <see cref="RequestException"/> with a message for the user.</summary>
    public static async Task<ChatRequest> ReadAsync(Stream stream, GatewayOptions options, CancellationToken cancellationToken)
    {
        JsonNode? node;
        try
        {
            node = await JsonNode.ParseAsync(stream, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken: cancellationToken);
            CheckText(node);
        }
        catch (JsonException)
        {
            throw new RequestException("The request body is not valid JSON.");
        }
        if (node is not JsonObject given)
            throw new RequestException("The request body must be a JSON object.");

        if (given["model"] is not JsonValue modelNode || !modelNode.TryGetValue<string>(out var model))
            throw new RequestException("'model' is required.", "model");
        if (!options.Models.Contains(model))
            throw new RequestException($"The model '{model}' does not exist or is not available to you.", "model", 404);
        if (given["messages"] is not JsonArray messages)
            throw new RequestException("'messages' must be a list.", "messages");
        if (given["functions"] is not null || given["function_call"] is not null)
            throw new RequestException("'functions' and 'function_call' are not supported; use 'tools' and 'tool_choice'.", "functions");
        CheckContent(messages);
        // One request, one reply: several would count as one against the limit on requests at once.
        if (given["n"] is { } n && Integer(n, "n") != 1)
            throw new RequestException("Only one reply per request is available: 'n' must be 1.", "n");

        var body = new JsonObject();
        foreach (var name in Forwarded)
        {
            if (given.TryGetPropertyValue(name, out var value) && value is not null)
                body[name] = value.DeepClone();
        }

        var streaming = Boolean(given["stream"], "stream");
        var wantsUsage = false;
        if (streaming)
        {
            if (given["stream_options"] is { } streamOptions)
            {
                if (streamOptions is not JsonObject o)
                    throw new RequestException("'stream_options' must be an object.", "stream_options");
                wantsUsage = Boolean(o["include_usage"], "stream_options.include_usage");
            }
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        }
        else
        {
            body.Remove("stream_options");
        }

        if (options.MaxOutputTokens > 0)
        {
            var asked = false;
            foreach (var name in (string[])["max_tokens", "max_completion_tokens"])
            {
                if (body[name] is not { } value)
                    continue;
                asked = true;
                // Some servers read a negative limit as none.
                if (Integer(value, name) is var tokens && (tokens < 0 || tokens > options.MaxOutputTokens))
                    body[name] = options.MaxOutputTokens;
            }
            if (!asked)
                body["max_tokens"] = options.MaxOutputTokens;
        }
        return new(body, model, streaming, wantsUsage);
    }

    /// <summary>A rough prompt size, for a request that ended before the server counted it. Images and files aren't included.</summary>
    public long EstimatePromptTokens() => Tokens(TextLength(Body["messages"]) + TextLength(Body["tools"]));

    /// <summary>About four characters to a token, for English text and code.</summary>
    public static long Tokens(long characters) => (characters + 3) / 4;

    private static long TextLength(JsonNode? node) => node switch
    {
        JsonObject o => o.Where(p => p.Key is not ("url" or "file_data" or "data")).Sum(p => TextLength(p.Value)),
        JsonArray a => a.Sum(TextLength),
        JsonValue v when v.TryGetValue<string>(out var text) => text.Length,
        _ => 0,
    };

    /// <summary>
    /// Media must come inside the request. Some model servers fetch a link they are given, which would
    /// let a user reach whatever the server can.
    /// </summary>
    private static void CheckContent(JsonArray messages)
    {
        foreach (var content in messages.OfType<JsonObject>().Select(m => m["content"]).OfType<JsonArray>())
            Check("content", content);

        static void Check(string name, JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (key, value) in o) Check(key, value);
                    break;
                case JsonArray a:
                    foreach (var value in a) Check(name, value);
                    break;
                // Usually {"image_url": {"url": "..."}}, but some servers also take an address under other names, such as "image".
                case JsonValue v when name != "text" && v.TryGetValue<string>(out var text) && !text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    && (name.EndsWith("url", StringComparison.OrdinalIgnoreCase) || text.Contains("://", StringComparison.Ordinal)):
                    throw new RequestException($"Links aren't fetched: send the media itself, as a 'data:' URL in '{name}'.", "messages");
            }
        }
    }

    /// <summary>JSON can escape half of a surrogate pair, which is not text and can't be written out again.</summary>
    private static void CheckText(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (_, value) in o) CheckText(value);
                break;
            case JsonArray a:
                foreach (var value in a) CheckText(value);
                break;
            case JsonValue v:
                try { v.TryGetValue<string>(out _); }
                catch (InvalidOperationException) { throw new RequestException("The request holds broken Unicode: half of a surrogate pair."); }
                break;
        }
    }

    private static bool Boolean(JsonNode? node, string name) =>
        node is null ? false : node is JsonValue v && v.TryGetValue<bool>(out var value) ? value : throw new RequestException($"'{name}' must be true or false.", name);

    private static long Integer(JsonNode node, string name) =>
        node is JsonValue v && v.TryGetValue<long>(out var value) ? value : throw new RequestException($"'{name}' must be a whole number.", name);
}

/// <summary>A request the gateway refuses, with a message the user may see.</summary>
public sealed class RequestException(string message, string? parameter = null, int status = 400) : Exception(message)
{
    public string? Parameter { get; } = parameter;

    public int Status { get; } = status;
}
