using System.Text;
using System.Text.Json;

namespace LlmLedger;

/// <summary>One proxied call, as written to the ledger file.</summary>
public sealed class CallRecord
{
    public DateTimeOffset Time;
    public string Endpoint = "";
    public Api Api;
    public string? Model;
    public int Status;
    public bool Stream;
    public Usage Usage = new();
    public long LatencyMs;
    public long? FirstTokenMs;
    public string? Tag;
    public string? Key;
    public string? Error;
    public double? CostUsd;
    public string? Request;
    public string? Response;

    public bool Failed => Status is 0 or >= 400;

    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("time", Time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
            w.WriteString("endpoint", Endpoint);
            w.WriteString("api", Api == Api.Anthropic ? "anthropic" : "openai");
            if (Model is null) w.WriteNull("model"); else w.WriteString("model", Model);
            w.WriteNumber("status", Status);
            w.WriteBoolean("stream", Stream);
            w.WriteBoolean("usage_reported", Usage.Reported);
            w.WriteNumber("input_tokens", Usage.Input);
            w.WriteNumber("cached_tokens", Usage.Cached);
            w.WriteNumber("cache_write_tokens", Usage.CacheWrite);
            w.WriteNumber("cache_write_1h_tokens", Usage.CacheWrite1h);
            w.WriteNumber("output_tokens", Usage.Output);
            w.WriteNumber("reasoning_tokens", Usage.Reasoning);
            if (CostUsd is double cost) w.WriteNumber("cost_usd", Math.Round(cost, 8)); else w.WriteNull("cost_usd");
            w.WriteNumber("latency_ms", LatencyMs);
            if (FirstTokenMs is long ttft) w.WriteNumber("first_token_ms", ttft);
            if (Tag is not null) w.WriteString("tag", Tag);
            if (Key is not null) w.WriteString("key", Key);
            if (Error is not null) w.WriteString("error", Error);
            if (Request is not null) w.WriteString("request", Request);
            if (Response is not null) w.WriteString("response", Response);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static CallRecord FromJson(JsonElement e)
    {
        string? S(string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        long L(string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt64() : 0;
        bool B(string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

        var time = S("time") ?? throw new FormatException("no time");
        return new CallRecord
        {
            Time = DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime(),
            Endpoint = S("endpoint") ?? "",
            Api = S("api") == "anthropic" ? Api.Anthropic : Api.OpenAI,
            Model = S("model"),
            Status = (int)L("status"),
            Stream = B("stream"),
            Usage = new Usage
            {
                Reported = B("usage_reported"),
                Input = L("input_tokens"),
                Cached = L("cached_tokens"),
                CacheWrite = L("cache_write_tokens"),
                CacheWrite1h = L("cache_write_1h_tokens"),
                Output = L("output_tokens"),
                Reasoning = L("reasoning_tokens"),
            },
            CostUsd = e.TryGetProperty("cost_usd", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : null,
            LatencyMs = L("latency_ms"),
            FirstTokenMs = e.TryGetProperty("first_token_ms", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() : null,
            Tag = S("tag"),
            Key = S("key"),
            Error = S("error"),
        };
    }
}

/// <summary>Appends records to a JSONL file, one line per call, safe to call from many threads.</summary>
public sealed class LedgerWriter(string path)
{
    readonly object gate = new();
    public string Path { get; } = path;

    public void Append(CallRecord record)
    {
        var line = record.ToJson() + "\n";
        lock (gate) File.AppendAllText(Path, line, new UTF8Encoding(false));
    }
}

public static class LedgerReader
{
    /// <summary>Reads every record; lines that are not records are counted and skipped.</summary>
    public static List<CallRecord> Read(string path, out int skipped)
    {
        var records = new List<CallRecord>();
        skipped = 0;
        if (!File.Exists(path)) return records;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Trim().Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                records.Add(CallRecord.FromJson(doc.RootElement));
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
            {
                skipped++;
            }
        }
        return records;
    }
}
