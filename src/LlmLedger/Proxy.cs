using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlmLedger;

public sealed class ProxyOptions
{
    public string Host = "127.0.0.1";
    public int Port = 4040;
    /// <summary>Where OpenAI-style requests go: OpenAI, OpenRouter, Ollama, vLLM, LM Studio...</summary>
    public Uri Upstream = new("https://api.openai.com");
    /// <summary>Where requests to /v1/messages go.</summary>
    public Uri Anthropic = new("https://api.anthropic.com");
    public string LogPath = "llmledger.jsonl";
    public double? DailyBudget;
    public bool LogBodies;
    /// <summary>Ask for usage in streamed chat completions, and hide that extra chunk from the client.</summary>
    public bool StreamUsage = true;
}

/// <summary>
/// A pass-through HTTP proxy for LLM APIs that writes one ledger record per call:
/// model, tokens, cost, latency, status. Requests and responses are passed on unchanged,
/// streams included, except for the one change described at <see cref="ProxyOptions.StreamUsage"/>.
/// </summary>
public sealed class Proxy : IDisposable
{
    const int MaxBodyLog = 200_000;

    static readonly HashSet<string> SkipRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authorization", "Transfer-Encoding",
        "TE", "Trailer", "Upgrade", "Content-Length", "Accept-Encoding", "Expect", "X-Ledger-Tag",
    };
    static readonly HashSet<string> ContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Encoding", "Content-Language", "Content-Location", "Content-MD5",
        "Content-Range", "Content-Disposition", "Expires", "Last-Modified", "Allow",
    };
    static readonly HashSet<string> SkipResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "Content-Length", "Trailer", "Upgrade", "Date", "Server",
    };

    readonly ProxyOptions options;
    readonly PriceTable prices;
    readonly LedgerWriter ledger;
    HttpListener listener = new();
    readonly HttpClient http;
    readonly object spendGate = new();
    DateOnly spendDay;
    double spentToday;

    public Proxy(ProxyOptions options, PriceTable prices)
    {
        this.options = options;
        this.prices = prices;
        ledger = new LedgerWriter(options.LogPath);
        if (options.Host is "0.0.0.0" or "*" or "+")
            listener.Prefixes.Add($"http://+:{options.Port}/");
        else if (options.Host is "127.0.0.1" or "localhost")
        {
            // Clients send either name in the Host header, and HttpListener matches on it.
            listener.Prefixes.Add($"http://127.0.0.1:{options.Port}/");
            listener.Prefixes.Add($"http://localhost:{options.Port}/");
        }
        else listener.Prefixes.Add($"http://{options.Host}:{options.Port}/");
        listener.IgnoreWriteExceptions = true;
        http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        { Timeout = Timeout.InfiniteTimeSpan };

        spendDay = DateOnly.FromDateTime(DateTime.UtcNow);
        if (options.DailyBudget is not null)
        {
            foreach (var r in LedgerReader.Read(options.LogPath, out _))
                if (DateOnly.FromDateTime(r.Time.UtcDateTime) == spendDay)
                    spentToday += prices.Cost(r.Model, r.Usage) ?? 0;
        }
    }

    public double SpentToday { get { lock (spendGate) return spentToday; } }

    public void Start()
    {
        try
        {
            listener.Start();
        }
        catch (HttpListenerException) when (OperatingSystem.IsWindows() && listener.Prefixes.Count == 2)
        {
            // Windows lets ordinary users listen on "localhost" but may refuse "127.0.0.1".
            listener = new HttpListener { IgnoreWriteExceptions = true };
            listener.Prefixes.Add($"http://localhost:{options.Port}/");
            listener.Start();
        }
        _ = AcceptLoop();
    }

    public void Dispose()
    {
        try { listener.Stop(); listener.Close(); } catch (ObjectDisposedException) { }
        http.Dispose();
    }

    async Task AcceptLoop()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch (Exception) { break; }
            _ = Task.Run(() => Handle(context));
        }
    }

    /// <summary>Splits an optional /t/TAG/ prefix off a path, for tools that only let you set a base URL.</summary>
    public static (string Path, string? Tag) SplitTag(string path)
    {
        if (!path.StartsWith("/t/", StringComparison.Ordinal)) return (path, null);
        int end = path.IndexOf('/', 3);
        if (end < 0) return (path, null);
        return (path[end..], CleanTag(Uri.UnescapeDataString(path[3..end])));
    }

    static string? CleanTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var clean = new string(tag.Trim().Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        return clean.Length == 0 ? null : clean[..Math.Min(clean.Length, 64)];
    }

    /// <summary>The last four characters of the API key: enough to tell keys apart, useless to anyone else.</summary>
    public static string? KeyHint(string? authorization, string? apiKey)
    {
        var key = apiKey;
        if (key is null && authorization is not null)
        {
            var parts = authorization.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            key = parts.Length == 2 ? parts[1] : parts.FirstOrDefault();
        }
        key = key?.Trim();
        if (string.IsNullOrEmpty(key)) return null;
        return key.Length < 12 ? "set" : "..." + key[^4..];
    }

    async Task Handle(HttpListenerContext context)
    {
        var req = context.Request;
        var res = context.Response;
        var clock = Stopwatch.StartNew();
        var raw = req.RawUrl ?? "/";
        int q = raw.IndexOf('?');
        var (path, pathTag) = SplitTag(q < 0 ? raw : raw[..q]);
        var query = q < 0 ? "" : raw[q..];

        if (path == "/llmledger/health")
        {
            await SendJson(res, 200, new JsonObject { ["ok"] = true, ["spent_today_usd"] = Math.Round(SpentToday, 6) });
            return;
        }

        bool logged = req.HttpMethod == "POST";
        var api = path.StartsWith("/v1/messages", StringComparison.Ordinal) ? Api.Anthropic : Api.OpenAI;
        var record = new CallRecord
        {
            Time = DateTimeOffset.UtcNow,
            Endpoint = path,
            Api = api,
            Tag = pathTag ?? CleanTag(req.Headers["X-Ledger-Tag"]),
            Key = KeyHint(req.Headers["Authorization"], req.Headers["x-api-key"] ?? req.Headers["api-key"]),
        };
        var reader = new UsageReader(api);
        StringBuilder? text = options.LogBodies ? new StringBuilder() : null;

        try
        {
            using var bodyBuffer = new MemoryStream();
            await req.InputStream.CopyToAsync(bodyBuffer);
            var body = bodyBuffer.ToArray();
            bool hideUsageChunk = false;

            if (body.Length > 0 && TryParse(body) is JsonObject json)
            {
                record.Model = Json.Str(json["model"]);
                record.Stream = Json.Bool(json["stream"]);
                if (options.StreamUsage && record.Stream && api == Api.OpenAI
                    && path.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    var streamOptions = json["stream_options"] as JsonObject;
                    if (!Json.Bool(streamOptions?["include_usage"]))
                    {
                        if (streamOptions is null) json["stream_options"] = streamOptions = new JsonObject();
                        streamOptions["include_usage"] = true;
                        hideUsageChunk = true;
                        body = Encoding.UTF8.GetBytes(json.ToJsonString());
                    }
                }
            }
            if (options.LogBodies && body.Length > 0) record.Request = Clip(Encoding.UTF8.GetString(body));

            if (logged && options.DailyBudget is double budget && OverBudget(budget, out var spent))
            {
                record.Status = 429;
                record.Error = "daily budget reached";
                await SendError(res, 429, "budget_exceeded",
                    $"llmledger: the daily budget of ${budget:0.00} is used up (${spent:0.00} spent today, UTC). Raise --daily-budget or wait for tomorrow.");
                return;
            }

            var upstream = api == Api.Anthropic ? options.Anthropic : options.Upstream;
            var target = new Uri(upstream.GetLeftPart(UriPartial.Authority) + upstream.AbsolutePath.TrimEnd('/') + path + query);
            using var message = new HttpRequestMessage(new HttpMethod(req.HttpMethod), target);
            if (body.Length > 0 || req.HasEntityBody) message.Content = new ByteArrayContent(body);
            foreach (var name in req.Headers.AllKeys)
            {
                if (name is null || SkipRequestHeaders.Contains(name)) continue;
                var values = req.Headers.GetValues(name) ?? [];
                if (ContentHeaders.Contains(name))
                {
                    message.Content ??= new ByteArrayContent(body);
                    message.Content.Headers.TryAddWithoutValidation(name, values);
                }
                else message.Headers.TryAddWithoutValidation(name, values);
            }

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                record.Status = 502;
                record.Error = "upstream unreachable: " + e.Message;
                await SendError(res, 502, "proxy_error", $"llmledger could not reach {upstream}: {e.Message}");
                return;
            }

            using (response)
            {
                record.Status = (int)response.StatusCode;
                res.StatusCode = record.Status;
                CopyHeaders(response, res);
                await using var stream = await response.Content.ReadAsStreamAsync();
                if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    res.SendChunked = true;
                    record.FirstTokenMs = await PipeEvents(stream, res.OutputStream, reader, hideUsageChunk, clock, text, api);
                    if (text is not null) record.Response = Clip(text.ToString());
                }
                else
                {
                    using var copy = new MemoryStream();
                    await stream.CopyToAsync(copy);
                    var bytes = copy.ToArray();
                    var parsed = TryParse(bytes);
                    reader.Read(parsed);
                    if (record.Failed) record.Error = ErrorMessage(parsed) ?? $"HTTP {record.Status}";
                    if (options.LogBodies) record.Response = Clip(Encoding.UTF8.GetString(bytes));
                    res.ContentLength64 = bytes.Length;
                    await res.OutputStream.WriteAsync(bytes);
                }
            }
        }
        catch (Exception e)
        {
            record.Status = record.Status == 0 ? 500 : record.Status;
            record.Error ??= "proxy error: " + e.Message;
            try { await SendError(res, 500, "proxy_error", "llmledger: " + e.Message); } catch { /* the client has gone */ }
        }
        finally
        {
            try { res.Close(); } catch { /* the client has gone */ }
            if (logged)
            {
                record.LatencyMs = clock.ElapsedMilliseconds;
                record.Model = reader.Model ?? record.Model;
                record.Usage = reader.Usage;
                record.CostUsd = reader.Usage.Reported ? prices.Cost(record.Model, record.Usage) : null;
                AddSpend(record.CostUsd ?? 0);
                try { ledger.Append(record); }
                catch (IOException e) { Console.Error.WriteLine($"llmledger: could not write {ledger.Path}: {e.Message}"); }
            }
        }
    }

    /// <summary>
    /// Passes server-sent events on as they arrive, reading usage from each. Returns the time to
    /// the first event in milliseconds.
    /// </summary>
    static async Task<long?> PipeEvents(Stream upstream, Stream client, UsageReader reader, bool hideUsageChunk,
        Stopwatch clock, StringBuilder? text, Api api)
    {
        long? first = null;
        var lines = new List<string>();
        using var input = new StreamReader(upstream, Encoding.UTF8);

        async Task Flush()
        {
            var data = string.Join("\n", lines.Where(l => l.StartsWith("data:", StringComparison.Ordinal))
                .Select(l => l.Length > 5 && l[5] == ' ' ? l[6..] : l[5..]));
            bool forward = true;
            if (data.Length > 0 && data[0] == '{')
            {
                var node = TryParse(Encoding.UTF8.GetBytes(data)) as JsonObject;
                reader.Read(node);
                if (node is not null)
                {
                    if (text is not null) text.Append(DeltaText(node, api));
                    // The usage chunk the client did not ask for: choices is empty and usage is set.
                    if (hideUsageChunk && node["choices"] is JsonArray { Count: 0 } && node["usage"] is JsonObject)
                        forward = false;
                }
            }
            if (forward)
            {
                if (first is null && data.Length > 0) first = clock.ElapsedMilliseconds;
                var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n\n");
                await client.WriteAsync(bytes);
                await client.FlushAsync();
            }
            lines.Clear();
        }

        string? line;
        while ((line = await input.ReadLineAsync()) is not null)
        {
            if (line.Length > 0) lines.Add(line);
            else if (lines.Count > 0) await Flush();
        }
        if (lines.Count > 0) await Flush();
        return first;
    }

    static string DeltaText(JsonObject node, Api api)
    {
        if (api == Api.Anthropic)
            return Json.Str(node["type"]) == "content_block_delta" ? Json.Str((node["delta"] as JsonObject)?["text"]) ?? "" : "";
        if (Json.Str(node["type"]) == "response.output_text.delta") return Json.Str(node["delta"]) ?? "";
        return node["choices"] is JsonArray { Count: > 0 } choices ? Json.Str(((choices[0] as JsonObject)?["delta"] as JsonObject)?["content"]) ?? "" : "";
    }

    static JsonNode? TryParse(byte[] bytes)
    {
        try { return JsonNode.Parse(bytes); }
        catch (JsonException) { return null; }
    }

    static string? ErrorMessage(JsonNode? body)
    {
        var error = (body as JsonObject)?["error"];
        var message = error is JsonObject ? Json.Str(error["message"]) : Json.Str(error);
        return message is null ? null : message[..Math.Min(message.Length, 300)];
    }

    static string Clip(string s) => s.Length <= MaxBodyLog ? s : s[..MaxBodyLog];

    static void CopyHeaders(HttpResponseMessage from, HttpListenerResponse to)
    {
        foreach (var (name, values) in from.Headers.Concat(from.Content.Headers))
        {
            if (SkipResponseHeaders.Contains(name)) continue;
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                to.ContentType = string.Join(", ", values);
                continue;
            }
            foreach (var value in values)
            {
                try { to.Headers.Add(name, value); }
                catch (ArgumentException) { /* a header HttpListener sets itself */ }
            }
        }
    }

    bool OverBudget(double budget, out double spent)
    {
        lock (spendGate)
        {
            RollDay();
            spent = spentToday;
            return spentToday >= budget;
        }
    }

    void AddSpend(double cost)
    {
        lock (spendGate)
        {
            RollDay();
            spentToday += cost;
        }
    }

    void RollDay()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (today != spendDay)
        {
            spendDay = today;
            spentToday = 0;
        }
    }

    static Task SendError(HttpListenerResponse res, int status, string type, string message) =>
        SendJson(res, status, new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["code"] = type },
        });

    static async Task SendJson(HttpListenerResponse res, int status, JsonObject body)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        res.StatusCode = status;
        res.ContentType = "application/json";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }
}
