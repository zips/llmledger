using System.Text.Json.Nodes;

namespace LlmLedger;

/// <summary>The token counts of one call, split the way providers bill them.</summary>
public sealed class Usage
{
    /// <summary>Input tokens billed at the normal input rate.</summary>
    public long Input;
    /// <summary>Input tokens read from the prompt cache.</summary>
    public long Cached;
    /// <summary>Input tokens written to the prompt cache (Anthropic's 5-minute cache).</summary>
    public long CacheWrite;
    /// <summary>Input tokens written to Anthropic's 1-hour cache.</summary>
    public long CacheWrite1h;
    public long Output;
    /// <summary>The part of Output spent on reasoning, when the provider reports it.</summary>
    public long Reasoning;
    /// <summary>Whether the response reported usage at all.</summary>
    public bool Reported;

    /// <summary>Every input token, cached or not: what long-context price tiers are based on.</summary>
    public long PromptTotal => Input + Cached + CacheWrite + CacheWrite1h;
}

/// <summary>Which request and response shapes to expect.</summary>
public enum Api { OpenAI, Anthropic }

/// <summary>
/// Collects the model name and token usage from a response body, or from the events of a
/// streamed response one at a time. Understands Chat Completions, Embeddings, the Responses
/// API and Anthropic Messages, and any server that copies their shapes.
/// </summary>
public sealed class UsageReader(Api api)
{
    public Usage Usage { get; } = new();
    public string? Model { get; private set; }

    public void Read(JsonNode? root)
    {
        if (root is not JsonObject obj) return;
        Take(obj);
        if (obj["message"] is JsonObject message) Take(message);    // Anthropic message_start
        if (obj["response"] is JsonObject response) Take(response); // Responses API events
    }

    void Take(JsonObject obj)
    {
        if (Json.Str(obj["model"]) is { Length: > 0 } model) Model = model;
        if (obj["usage"] is JsonObject usage) Merge(usage);
    }

    void Merge(JsonObject u)
    {
        var x = Usage;
        x.Reported = true;
        if (api == Api.Anthropic)
        {
            // Stream events carry part of the usage each (message_start, then message_delta),
            // so only the fields present are taken.
            if (Json.Long(u, "input_tokens") is long input) x.Input = input;
            if (Json.Long(u, "cache_read_input_tokens") is long read) x.Cached = read;
            var creation = u["cache_creation"] as JsonObject;
            var short5m = Json.Long(creation, "ephemeral_5m_input_tokens");
            var long1h = Json.Long(creation, "ephemeral_1h_input_tokens");
            if (short5m is not null || long1h is not null)
            {
                x.CacheWrite = short5m ?? 0;
                x.CacheWrite1h = long1h ?? 0;
            }
            else if (Json.Long(u, "cache_creation_input_tokens") is long written)
            {
                x.CacheWrite = written;
                x.CacheWrite1h = 0;
            }
            if (Json.Long(u, "output_tokens") is long output) x.Output = output;
            return;
        }
        if (Json.Long(u, "prompt_tokens") is long prompt)
        {
            // Chat Completions and Embeddings: prompt_tokens includes the cached ones.
            long cached = Json.Long(u["prompt_tokens_details"] as JsonObject, "cached_tokens") ?? 0;
            x.Cached = cached;
            x.Input = Math.Max(0, prompt - cached);
            x.Output = Json.Long(u, "completion_tokens") ?? 0;
            x.Reasoning = Json.Long(u["completion_tokens_details"] as JsonObject, "reasoning_tokens") ?? 0;
        }
        else if (Json.Long(u, "input_tokens") is long input)
        {
            // Responses API.
            long cached = Json.Long(u["input_tokens_details"] as JsonObject, "cached_tokens") ?? 0;
            x.Cached = cached;
            x.Input = Math.Max(0, input - cached);
            x.Output = Json.Long(u, "output_tokens") ?? 0;
            x.Reasoning = Json.Long(u["output_tokens_details"] as JsonObject, "reasoning_tokens") ?? 0;
        }
    }
}

/// <summary>Small helpers for reading JsonNode values without exceptions.</summary>
public static class Json
{
    public static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool Bool(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static long? Long(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        return null;
    }

    public static double? Double(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        return v.TryGetValue<double>(out var d) ? d : null;
    }
}
