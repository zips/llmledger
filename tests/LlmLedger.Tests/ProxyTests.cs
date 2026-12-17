using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LlmLedger;

/// <summary>A stand-in for an LLM API that answers like OpenAI and Anthropic do.</summary>
sealed class FakeApi : IDisposable
{
    readonly HttpListener listener = new();
    public int Port { get; } = Ports.Free();
    public int Hits;
    public string? LastPath;
    public string? LastBody;
    public WebHeaderCollection? LastHeaders;

    public FakeApi()
    {
        listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext c;
                try { c = await listener.GetContextAsync(); } catch { break; }
                _ = Task.Run(() => Answer(c));
            }
        });
    }

    public Uri Url => new($"http://127.0.0.1:{Port}");

    async Task Answer(HttpListenerContext c)
    {
        Interlocked.Increment(ref Hits);
        var path = c.Request.Url!.AbsolutePath;
        var body = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
        LastPath = path;
        LastBody = body;
        LastHeaders = (WebHeaderCollection)c.Request.Headers;
        var json = body.Length > 0 ? JsonNode.Parse(body) as JsonObject : null;
        var res = c.Response;
        if (path.EndsWith("/v1/models", StringComparison.Ordinal))
        {
            await Send(res, 200, """{"object":"list","data":[{"id":"gpt-6.2-sol"}]}""");
        }
        else if (path.EndsWith("/v1/error", StringComparison.Ordinal))
        {
            await Send(res, 429, """{"error":{"message":"Rate limit reached for gpt-6.2-sol","type":"requests"}}""");
        }
        else if (path.EndsWith("/v1/messages", StringComparison.Ordinal))
        {
            await Stream(res, [
                "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"model\":\"claude-sonnet-5-5\",\"usage\":{\"input_tokens\":10,\"cache_creation_input_tokens\":2000,\"cache_read_input_tokens\":5000,\"output_tokens\":1}}}",
                "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi there\"}}",
                "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":42}}",
                "event: message_stop\ndata: {\"type\":\"message_stop\"}",
            ]);
        }
        else if (Json.Bool(json?["stream"]))
        {
            bool usage = Json.Bool(json?["stream_options"]?["include_usage"]);
            string Chunk(string text) => $"data: {{\"id\":\"c1\",\"model\":\"gpt-6.2-sol-2026-11-20\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{text}\"}}}}]{(usage ? ",\"usage\":null" : "")}}}";
            var events = new List<string> { ": keep-alive comment", Chunk("Hel"), Chunk("lo") };
            if (usage) events.Add("data: {\"id\":\"c1\",\"model\":\"gpt-6.2-sol-2026-11-20\",\"choices\":[],\"usage\":{\"prompt_tokens\":1200,\"completion_tokens\":50,\"prompt_tokens_details\":{\"cached_tokens\":1000}}}");
            events.Add("data: [DONE]");
            await Stream(res, events);
        }
        else
        {
            res.Headers.Add("x-request-id", "req_123");
            await Send(res, 200, """
                {"id":"c2","model":"gpt-6.2-sol-2026-11-20","choices":[{"message":{"role":"assistant","content":"Hello"}}],
                 "usage":{"prompt_tokens":1000,"completion_tokens":100,"prompt_tokens_details":{"cached_tokens":400}}}
                """);
        }
    }

    static async Task Send(HttpListenerResponse res, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        res.StatusCode = status;
        res.ContentType = "application/json";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    static async Task Stream(HttpListenerResponse res, List<string> events)
    {
        res.ContentType = "text/event-stream";
        res.SendChunked = true;
        foreach (var e in events)
        {
            await res.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(e + "\n\n"));
            await res.OutputStream.FlushAsync();
            await Task.Delay(5);
        }
        res.Close();
    }

    public void Dispose() => listener.Close();
}

static class Ports
{
    public static int Free()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>A running proxy in front of a FakeApi, with its own ledger file.</summary>
sealed class Setup : IDisposable
{
    public readonly FakeApi Api = new();
    public readonly Proxy Proxy;
    public readonly ProxyOptions Options;
    public readonly HttpClient Client = new();
    public readonly string Log = Path.Combine(Path.GetTempPath(), $"llmledger-test-{Guid.NewGuid():N}.jsonl");

    public Setup(Action<ProxyOptions>? configure = null)
    {
        Options = new ProxyOptions { Port = Ports.Free(), Upstream = Api.Url, Anthropic = Api.Url, LogPath = Log };
        configure?.Invoke(Options);
        Proxy = new Proxy(Options, PriceTable.BuiltIn());
        Proxy.Start();
    }

    public string Url(string path) => $"http://127.0.0.1:{Options.Port}{path}";

    public async Task<HttpResponseMessage> Post(string path, string body, params (string, string)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url(path)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await Client.SendAsync(request);
    }

    /// <summary>The ledger is written just after the response ends, so wait for it.</summary>
    public async Task<List<CallRecord>> Records(int count)
    {
        for (int i = 0; i < 200; i++)
        {
            var records = LedgerReader.Read(Log, out _);
            if (records.Count >= count) return records;
            await Task.Delay(10);
        }
        return LedgerReader.Read(Log, out _);
    }

    public void Dispose()
    {
        Proxy.Dispose();
        Api.Dispose();
        Client.Dispose();
        File.Delete(Log);
    }
}

public static class ProxyTests
{
    public static async Task PassesCallsThroughAndRecordsThem()
    {
        using var s = new Setup();
        var response = await s.Post("/v1/chat/completions", """{"model":"gpt-6.2-sol","messages":[{"role":"user","content":"Hi"}]}""",
            ("Authorization", "Bearer sk-proj-test-key-abcdefghij1234"), ("X-Ledger-Tag", "checkout"));
        var body = await response.Content.ReadAsStringAsync();
        Check.Equal(HttpStatusCode.OK, response.StatusCode);
        Check.Contains("\"content\":\"Hello\"", body);
        Check.Equal("req_123", response.Headers.GetValues("x-request-id").Single(), "upstream headers come back");
        Check.Equal("Bearer sk-proj-test-key-abcdefghij1234", s.Api.LastHeaders?["Authorization"], "the key reaches the API");
        Check.Equal(null, s.Api.LastHeaders?["X-Ledger-Tag"], "the tag header stays with the proxy");
        Check.Equal("/v1/chat/completions", s.Api.LastPath);

        var r = (await s.Records(1)).Single();
        Check.Equal("gpt-6.2-sol-2026-11-20", r.Model, "the model the API reports");
        Check.Equal(200, r.Status);
        Check.Equal(600L, r.Usage.Input);
        Check.Equal(400L, r.Usage.Cached);
        Check.Equal(100L, r.Usage.Output);
        Check.Near((600 * 2.0 + 400 * 0.10 + 100 * 10.0) / 1e6, r.CostUsd);
        Check.Equal("checkout", r.Tag);
        Check.Equal("...1234", r.Key);
        Check.True(!File.ReadAllText(s.Log).Contains("sk-proj", StringComparison.Ordinal), "the key is never written down");
        Check.True(!File.ReadAllText(s.Log).Contains("\"Hi\"", StringComparison.Ordinal), "prompts are not kept by default");
    }

    public static async Task StreamsGetUsageWithoutTheClientSeeingTheExtraChunk()
    {
        using var s = new Setup(o => o.LogBodies = true);
        var response = await s.Post("/v1/chat/completions", """{"model":"gpt-6.2-sol","stream":true,"messages":[]}""");
        var body = await response.Content.ReadAsStringAsync();
        Check.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Check.Contains("\"content\":\"Hel\"", body);
        Check.Contains("data: [DONE]", body);
        Check.Contains(": keep-alive comment", body);
        Check.True(!body.Contains("\"choices\":[]", StringComparison.Ordinal), "the usage chunk is hidden: " + body);
        Check.Contains("\"include_usage\":true", s.Api.LastBody, "usage was asked for");

        var r = (await s.Records(1)).Single();
        Check.True(r.Stream, "stream");
        Check.Equal(200L, r.Usage.Input);
        Check.Equal(1000L, r.Usage.Cached);
        Check.Equal(50L, r.Usage.Output);
        Check.True(r.FirstTokenMs is not null && r.FirstTokenMs <= r.LatencyMs, "time to first token");
        var saved = LedgerFileText(s);
        Check.Contains("\"response\":\"Hello\"", saved, "with --log-bodies the reply text is kept");
    }

    static string LedgerFileText(Setup s) => File.ReadAllText(s.Log);

    public static async Task StreamsKeepTheUsageChunkWhenTheClientAskedForIt()
    {
        using var s = new Setup();
        var response = await s.Post("/v1/chat/completions",
            """{"model":"gpt-6.2-sol","stream":true,"stream_options":{"include_usage":true},"messages":[]}""");
        var body = await response.Content.ReadAsStringAsync();
        Check.Contains("\"choices\":[]", body);
        Check.Equal(50L, (await s.Records(1)).Single().Usage.Output);
    }

    public static async Task AnthropicStreamsAreCountedWithCacheTokens()
    {
        using var s = new Setup();
        var response = await s.Post("/v1/messages", """{"model":"claude-sonnet-5-5","stream":true,"max_tokens":100,"messages":[]}""",
            ("x-api-key", "sk-ant-api03-test-0000000000wxyz"), ("anthropic-version", "2023-06-01"));
        var body = await response.Content.ReadAsStringAsync();
        Check.Contains("event: message_delta", body);
        Check.Equal("2023-06-01", s.Api.LastHeaders?["anthropic-version"]);

        var r = (await s.Records(1)).Single();
        Check.Equal(Api.Anthropic, r.Api);
        Check.Equal(10L, r.Usage.Input);
        Check.Equal(2000L, r.Usage.CacheWrite);
        Check.Equal(5000L, r.Usage.Cached);
        Check.Equal(42L, r.Usage.Output);
        Check.Near((10 * 2 + 2000 * 2.5 + 5000 * 0.10 + 42 * 10) / 1e6, r.CostUsd);
        Check.Equal("...wxyz", r.Key);
    }

    public static async Task TagsCanBePartOfTheBaseUrl()
    {
        using var s = new Setup();
        await s.Post("/t/nightly-evals/v1/chat/completions", """{"model":"gpt-6.2-sol","messages":[]}""");
        Check.Equal("/v1/chat/completions", s.Api.LastPath);
        Check.Equal("nightly-evals", (await s.Records(1)).Single().Tag);
    }

    public static async Task UpstreamPathsAreKept()
    {
        using var s = new Setup(o => o.Upstream = new Uri(o.Upstream, "/api/"));
        await s.Post("/v1/chat/completions?trace=1", """{"model":"gpt-6.2-sol","messages":[]}""");
        Check.Equal("/api/v1/chat/completions", s.Api.LastPath);
    }

    public static async Task ApiErrorsArePassedOnAndRecorded()
    {
        using var s = new Setup();
        var response = await s.Post("/v1/error", """{"model":"gpt-6.2-sol"}""");
        Check.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Check.Contains("Rate limit reached", await response.Content.ReadAsStringAsync());
        var r = (await s.Records(1)).Single();
        Check.Equal(429, r.Status);
        Check.Equal("Rate limit reached for gpt-6.2-sol", r.Error);
        Check.Equal(null, r.CostUsd);
    }

    public static async Task AnUnreachableApiGivesA502()
    {
        using var s = new Setup(o => o.Upstream = new Uri($"http://127.0.0.1:{Ports.Free()}"));
        var response = await s.Post("/v1/chat/completions", """{"model":"gpt-6.2-sol"}""");
        Check.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Check.Contains("llmledger could not reach", await response.Content.ReadAsStringAsync());
        Check.Equal(502, (await s.Records(1)).Single().Status);
    }

    public static async Task TheDailyBudgetStopsCallsOnceSpent()
    {
        using var s = new Setup(o => o.DailyBudget = 0.001);
        var first = await s.Post("/v1/chat/completions", """{"model":"gpt-6.2-sol"}""");
        Check.Equal(HttpStatusCode.OK, first.StatusCode);
        await s.Records(1);
        var second = await s.Post("/v1/chat/completions", """{"model":"gpt-6.2-sol"}""");
        Check.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Check.Contains("budget_exceeded", await second.Content.ReadAsStringAsync());
        Check.Equal(1, s.Api.Hits, "the second call never reached the API");
        var records = await s.Records(2);
        Check.Equal(429, records[1].Status);

        // A restarted proxy remembers today's spending from the ledger.
        using var again = new Proxy(new ProxyOptions { Port = Ports.Free(), LogPath = s.Log, DailyBudget = 1 }, PriceTable.BuiltIn());
        Check.Near(records[0].CostUsd!.Value, again.SpentToday);
    }

    public static async Task OnlyPostsAreRecorded()
    {
        using var s = new Setup();
        var models = await s.Client.GetStringAsync(s.Url("/v1/models"));
        Check.Contains("gpt-6.2-sol", models);
        var health = await s.Client.GetStringAsync(s.Url("/llmledger/health"));
        Check.Contains("\"ok\":true", health);
        await s.Post("/v1/chat/completions", """{"model":"gpt-6.2-sol"}""");
        Check.Equal(1, (await s.Records(1)).Count);
    }

    public static async Task ManyCallsAtOnce()
    {
        using var s = new Setup();
        var calls = Enumerable.Range(0, 40).Select(i => s.Post("/v1/chat/completions",
            i % 2 == 0 ? """{"model":"gpt-6.2-sol"}""" : """{"model":"gpt-6.2-sol","stream":true}""")).ToList();
        var responses = await Task.WhenAll(calls);
        Check.True(responses.All(r => r.StatusCode == HttpStatusCode.OK), "all succeeded");
        var records = await s.Records(40);
        Check.Equal(40, records.Count);
        Check.Equal(20 * 100L + 20 * 50L, records.Sum(r => r.Usage.Output));
    }
}
