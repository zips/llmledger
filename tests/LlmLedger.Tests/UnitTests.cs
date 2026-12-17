using System.Text.Json;
using System.Text.Json.Nodes;
using LlmLedger;

public static class UsageTests
{
    static Usage Read(Api api, params string[] bodies)
    {
        var reader = new UsageReader(api);
        foreach (var body in bodies) reader.Read(JsonNode.Parse(body));
        return reader.Usage;
    }

    public static Task ChatCompletionsSplitCachedTokens()
    {
        var u = Read(Api.OpenAI, """
            {"model":"gpt-6.2-sol","usage":{"prompt_tokens":1000,"completion_tokens":120,
             "prompt_tokens_details":{"cached_tokens":400},"completion_tokens_details":{"reasoning_tokens":80}}}
            """);
        Check.Equal(600L, u.Input, "input");
        Check.Equal(400L, u.Cached, "cached");
        Check.Equal(120L, u.Output, "output");
        Check.Equal(80L, u.Reasoning, "reasoning");
        Check.True(u.Reported, "usage reported");
        return Task.CompletedTask;
    }

    public static Task ResponsesApiAndEmbeddings()
    {
        var r = Read(Api.OpenAI, """
            {"type":"response.completed","response":{"model":"gpt-6.1-terra","usage":{"input_tokens":900,
             "input_tokens_details":{"cached_tokens":100},"output_tokens":50,"output_tokens_details":{"reasoning_tokens":10}}}}
            """);
        Check.Equal(800L, r.Input);
        Check.Equal(100L, r.Cached);
        Check.Equal(50L, r.Output);
        Check.Equal(10L, r.Reasoning);

        var e = Read(Api.OpenAI, """{"object":"list","model":"text-embedding-3-small","usage":{"prompt_tokens":37,"total_tokens":37}}""");
        Check.Equal(37L, e.Input);
        Check.Equal(0L, e.Output);
        return Task.CompletedTask;
    }

    public static Task AnthropicStreamMergesEvents()
    {
        var reader = new UsageReader(Api.Anthropic);
        reader.Read(JsonNode.Parse("""
            {"type":"message_start","message":{"model":"claude-sonnet-5-5","usage":{"input_tokens":12,
             "cache_creation_input_tokens":3000,"cache_read_input_tokens":9000,"output_tokens":1}}}
            """));
        reader.Read(JsonNode.Parse("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hi"}}"""));
        reader.Read(JsonNode.Parse("""{"type":"message_delta","usage":{"output_tokens":77}}"""));
        var u = reader.Usage;
        Check.Equal("claude-sonnet-5-5", reader.Model);
        Check.Equal(12L, u.Input);
        Check.Equal(3000L, u.CacheWrite);
        Check.Equal(9000L, u.Cached);
        Check.Equal(77L, u.Output);
        Check.Equal(12_012L, u.PromptTotal);
        return Task.CompletedTask;
    }

    public static Task AnthropicOneHourCacheIsSeparate()
    {
        var u = Read(Api.Anthropic, """
            {"model":"claude-opus-5-5","usage":{"input_tokens":5,"cache_creation_input_tokens":300,
             "cache_creation":{"ephemeral_5m_input_tokens":100,"ephemeral_1h_input_tokens":200},"output_tokens":9}}
            """);
        Check.Equal(100L, u.CacheWrite);
        Check.Equal(200L, u.CacheWrite1h);
        return Task.CompletedTask;
    }

    public static Task NullUsageIsIgnored()
    {
        var u = Read(Api.OpenAI, """{"choices":[{"delta":{"content":"x"}}],"usage":null}""", "[1,2]", "\"text\"");
        Check.True(!u.Reported, "no usage yet");
        return Task.CompletedTask;
    }
}

public static class PriceTests
{
    static readonly PriceTable Prices = PriceTable.BuiltIn();

    public static Task BuiltInListLoads()
    {
        Check.True(Prices.Models.Count > 20, "built-in prices");
        Check.Equal("2026-12-17", Prices.Updated);
        return Task.CompletedTask;
    }

    public static Task DatedNamesUseTheBaseModel()
    {
        Check.Equal("gpt-6.2-sol", Prices.Find("gpt-6.2-sol-2026-11-20")?.Name);
        Check.Equal("claude-haiku-4-5", Prices.Find("claude-haiku-4-5-20251001")?.Name);
        Check.Equal("claude-opus-4-1", Prices.Find("claude-opus-4-1@20250805")?.Name);
        Check.Equal("claude-opus-5-5", Prices.Find("claude-opus-5-5")?.Name);
        Check.Equal("claude-opus-5", Prices.Find("claude-opus-5-20260601")?.Name);
        Check.Equal("gpt-6.2-sol", Prices.Find("openai/gpt-6.2-sol")?.Name, "OpenRouter prefix");
        Check.Equal("gpt-6.2-sol", Prices.Find("GPT-6.2-SOL")?.Name, "case");
        return Task.CompletedTask;
    }

    public static Task OtherVariantsGetNoPriceRatherThanAWrongOne()
    {
        Check.Equal(null, Prices.Find("gpt-5.4-mini")?.Name);
        Check.Equal(null, Prices.Find("claude-opus-5-6")?.Name);
        Check.Equal(null, Prices.Find("gpt-6.2-sol-fast")?.Name);
        Check.Equal(null, Prices.Find("llama3.2:3b")?.Name);
        Check.Equal(null, Prices.Find(null)?.Name);
        return Task.CompletedTask;
    }

    public static Task CostUsesCacheAndLongPromptRates()
    {
        var u = new Usage { Input = 600, Cached = 400, Output = 100 };
        Check.Near((600 * 2.0 + 400 * 0.10 + 100 * 10.0) / 1e6, Prices.Cost("gpt-6.2-sol", u));

        var writes = new Usage { Input = 10, CacheWrite = 2000, CacheWrite1h = 1000, Cached = 5000, Output = 42 };
        Check.Near((10 * 2 + 2000 * 2.5 + 1000 * 4 + 5000 * 0.10 + 42 * 10) / 1e6, Prices.Cost("claude-sonnet-5-5", writes));

        var small = new Usage { Input = 100_000, Output = 1000 };
        var large = new Usage { Input = 100_001, Output = 1000 };
        Check.Near((100_000 * 0.10 + 1000 * 0.50) / 1e6, Prices.Cost("claude-haiku-5-5", small), "at the limit");
        Check.Near((100_001 * 0.50 + 1000 * 2.50) / 1e6, Prices.Cost("claude-haiku-5-5", large), "above the limit");

        // No cached price listed: cached tokens cost the input price.
        Check.Near((1000 * 30.0) / 1e6, Prices.Cost("gpt-5.5-pro", new Usage { Cached = 1000 }));
        return Task.CompletedTask;
    }

    public static Task FilesAddAndOverride()
    {
        var table = PriceTable.BuiltIn();
        table.Add("""{"llama3.2:3b":{"input":0,"output":0},"gpt-6.2-sol":{"input":1,"output":5}}""", "mine.json");
        Check.Near(0, table.Cost("llama3.2:3b", new Usage { Input = 5000 }));
        Check.Near(1000 * 1.0 / 1e6, table.Cost("gpt-6.2-sol", new Usage { Input = 1000 }));
        Check.Throws<PriceError>(() => table.Add("""{"models":{"x":{"input":1}}}""", "bad.json"), "x needs an \"output\" price");
        Check.Throws<PriceError>(() => table.Add("{nope", "broken.json"), "broken.json is not valid JSON");
        Check.Throws<PriceError>(() => table.Add("""{"x":{"input":1,"output":1,"above":{"input":2,"output":2}}}""", "f"), "needs \"tokens\"");
        return Task.CompletedTask;
    }
}

public static class LedgerTests
{
    public static Task RecordsRoundTrip()
    {
        var record = new CallRecord
        {
            Time = new DateTimeOffset(2026, 12, 17, 9, 30, 0, TimeSpan.Zero),
            Endpoint = "/v1/messages",
            Api = Api.Anthropic,
            Model = "claude-sonnet-5-5",
            Status = 200,
            Stream = true,
            Usage = new Usage { Input = 1, Cached = 2, CacheWrite = 3, CacheWrite1h = 4, Output = 5, Reasoning = 0, Reported = true },
            LatencyMs = 1234,
            FirstTokenMs = 210,
            Tag = "support-bot",
            Key = "...abcd",
            CostUsd = 0.000123,
        };
        var json = record.ToJson();
        Check.Contains("\"time\":\"2026-12-17T09:30:00.000Z\"", json);
        using var doc = JsonDocument.Parse(json);
        var back = CallRecord.FromJson(doc.RootElement);
        Check.Equal(record.ToJson(), back.ToJson());
        Check.True(!json.Contains("request"), "bodies are left out unless asked");
        return Task.CompletedTask;
    }

    public static Task ReaderSkipsLinesThatAreNotRecords()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, """
            {"time":"2026-12-17T10:00:00Z","model":"a","status":200}
            not json

            {"no":"time"}
            {"time":"2026-12-17T11:00:00Z","model":"b","status":500}
            """);
        var records = LedgerReader.Read(path, out var skipped);
        Check.Equal(2, records.Count);
        Check.Equal(2, skipped);
        Check.True(records[1].Failed, "status 500 is a failure");
        File.Delete(path);
        return Task.CompletedTask;
    }

    public static Task KeysAndTags()
    {
        Check.Equal("...wxyz", Proxy.KeyHint("Bearer sk-proj-abcdefghijklmnopqrstuvwxyz", null));
        Check.Equal("...9876", Proxy.KeyHint(null, "sk-ant-api03-0000000009876"));
        Check.Equal("set", Proxy.KeyHint("Bearer ollama", null));
        Check.Equal(null, Proxy.KeyHint(null, null));
        Check.Equal(("/v1/chat/completions", (string?)"my-app"), Proxy.SplitTag("/t/my-app/v1/chat/completions"));
        Check.Equal(("/v1/chat/completions", (string?)null), Proxy.SplitTag("/v1/chat/completions"));
        Check.Equal(("/v1/x", (string?)"badtag"), Proxy.SplitTag("/t/bad%20tag!/v1/x"));
        return Task.CompletedTask;
    }
}

public static class ReportTests
{
    static CallRecord R(string time, string model, long input, long output, long latency, int status = 200, string? tag = null) => new()
    {
        Time = DateTimeOffset.Parse(time),
        Model = model,
        Status = status,
        Tag = tag,
        Endpoint = "/v1/chat/completions",
        LatencyMs = latency,
        Usage = new Usage { Input = input, Output = output, Reported = status < 400 },
    };

    static readonly List<CallRecord> Records =
    [
        R("2026-12-15T10:00:00Z", "gpt-6.2-sol-2026-11-20", 1_000_000, 100_000, 800, tag: "search"),
        R("2026-12-15T11:00:00Z", "gpt-6.2-sol", 500_000, 0, 1200, tag: "search"),
        R("2026-12-16T09:00:00Z", "claude-sonnet-5-5", 200_000, 50_000, 3000, tag: "chat"),
        R("2026-12-16T09:05:00Z", "claude-sonnet-5-5", 0, 0, 90, status: 529, tag: "chat"),
        R("2026-12-17T08:00:00Z", "llama3.2:3b", 4000, 900, 400),
    ];

    public static Task GroupsByModelSortedByCost()
    {
        var report = Report.Build(Records, PriceTable.BuiltIn(), new ReportOptions());
        Check.Equal("gpt-6.2-sol-2026-11-20", report.Rows[0].Key);
        Check.Near(3.0, report.Rows[0].Cost, "1M input at $2 + 100k output at $10");
        var sonnet = report.Rows.Single(r => r.Key == "claude-sonnet-5-5");
        Check.Equal(2, sonnet.Calls);
        Check.Equal(1, sonnet.Errors);
        Check.Near(0.9, sonnet.Cost);
        Check.Equal(3000L, sonnet.P50Ms, "failed calls are left out of latency");
        Check.Near(3.0 + 1.0 + 0.9, report.Total.Cost);
        Check.Equal(1, report.Total.Unpriced);
        Check.Equal("llama3.2:3b", report.UnpricedModels.Single());
        return Task.CompletedTask;
    }

    public static Task GroupsByDayAndTagWithDateRange()
    {
        var byDay = Report.Build(Records, PriceTable.BuiltIn(), new ReportOptions { By = "day" });
        Check.Equal("2026-12-15,2026-12-16,2026-12-17", string.Join(",", byDay.Rows.Select(r => r.Key)));

        var byTag = Report.Build(Records, PriceTable.BuiltIn(), new ReportOptions
        {
            By = "tag", Since = new DateOnly(2026, 12, 16), Until = new DateOnly(2026, 12, 16),
        });
        Check.Equal("chat", byTag.Rows.Single().Key);
        Check.Equal(2, byTag.Total.Calls);
        Check.Throws<ArgumentException>(() => Report.Build(Records, PriceTable.BuiltIn(), new ReportOptions { By = "colour" }));
        return Task.CompletedTask;
    }

    public static Task TextAndJsonOutput()
    {
        var report = Report.Build(Records, PriceTable.BuiltIn(), new ReportOptions());
        var text = report.ToText();
        Check.Contains("model ", text);
        Check.Contains("$3.00", text);
        Check.Contains("$4.90*", text);
        Check.Contains("no price for llama3.2:3b", text);
        Check.Contains("1,000,000", text.Split('\n').First(l => l.StartsWith("gpt-6.2-sol-2026", StringComparison.Ordinal)));

        using var doc = JsonDocument.Parse(report.ToJson());
        Check.Equal(5, doc.RootElement.GetProperty("total").GetProperty("calls").GetInt32());
        Check.Equal("llama3.2:3b", doc.RootElement.GetProperty("unpriced_models")[0].GetString());
        return Task.CompletedTask;
    }

    public static Task Formats()
    {
        Check.Equal("$0", Report.FormatCost(0));
        Check.Equal("$0.0042", Report.FormatCost(0.0042));
        Check.Equal("$0.000027", Report.FormatCost(0.000027));
        Check.Equal("$0.50", Report.FormatCost(0.5));
        Check.Equal("$0.00078", Report.FormatCost(0.00078));
        Check.Equal("$1,234.50", Report.FormatCost(1234.5));
        Check.Equal("850ms", Report.FormatMs(850));
        Check.Equal("1.2s", Report.FormatMs(1234));
        Check.Equal("-", Report.FormatMs(null));
        Check.Equal(95L, Report.Percentile(Enumerable.Range(1, 100).Select(i => (long)i).ToList(), 0.95));
        return Task.CompletedTask;
    }
}
