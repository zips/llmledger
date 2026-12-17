using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LlmLedger;

public sealed class ReportOptions
{
    /// <summary>model, day, tag, key, endpoint or status.</summary>
    public string By = "model";
    public DateOnly? Since;
    public DateOnly? Until;
    public bool Json;
}

public sealed class ReportRow
{
    public string Key = "";
    public int Calls;
    public int Errors;
    public long Input;
    public long Cached;
    public long Output;
    public double Cost;
    /// <summary>Calls whose model has no price, so <see cref="Cost"/> leaves them out.</summary>
    public int Unpriced;
    public long? P50Ms;
    public long? P95Ms;
}

public sealed class Report
{
    public static readonly string[] Groupings = ["model", "day", "tag", "key", "endpoint", "status"];

    public List<ReportRow> Rows { get; } = [];
    public ReportRow Total { get; private set; } = new() { Key = "total" };
    public SortedSet<string> UnpricedModels { get; } = new(StringComparer.Ordinal);
    public string By { get; private set; } = "model";

    public static Report Build(IEnumerable<CallRecord> records, PriceTable prices, ReportOptions options)
    {
        if (!Groupings.Contains(options.By))
            throw new ArgumentException($"--by must be one of {string.Join(", ", Groupings)}");
        var report = new Report { By = options.By };
        var chosen = records.Where(r =>
        {
            var day = DateOnly.FromDateTime(r.Time.UtcDateTime);
            return (options.Since is null || day >= options.Since) && (options.Until is null || day <= options.Until);
        }).ToList();

        string GroupKey(CallRecord r) => options.By switch
        {
            "day" => r.Time.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "tag" => r.Tag ?? "(no tag)",
            "key" => r.Key ?? "(no key)",
            "endpoint" => r.Endpoint,
            "status" => r.Status.ToString(CultureInfo.InvariantCulture),
            _ => r.Model ?? "(unknown model)",
        };

        foreach (var group in chosen.GroupBy(GroupKey))
            report.Rows.Add(Summarize(group.Key, group, prices, report.UnpricedModels));
        report.Total = Summarize("total", chosen, prices, report.UnpricedModels);

        if (options.By == "day") report.Rows.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        else report.Rows.Sort((a, b) => b.Cost != a.Cost ? b.Cost.CompareTo(a.Cost) : b.Calls != a.Calls ? b.Calls.CompareTo(a.Calls) : string.CompareOrdinal(a.Key, b.Key));
        return report;
    }

    static ReportRow Summarize(string key, IEnumerable<CallRecord> records, PriceTable prices, SortedSet<string> unpriced)
    {
        var row = new ReportRow { Key = key };
        var latencies = new List<long>();
        foreach (var r in records)
        {
            row.Calls++;
            if (r.Failed) row.Errors++;
            else latencies.Add(r.LatencyMs);
            row.Input += r.Usage.Input + r.Usage.CacheWrite + r.Usage.CacheWrite1h;
            row.Cached += r.Usage.Cached;
            row.Output += r.Usage.Output;
            if (!r.Usage.Reported) continue;
            if (prices.Cost(r.Model, r.Usage) is double cost) row.Cost += cost;
            else
            {
                row.Unpriced++;
                unpriced.Add(r.Model ?? "(unknown model)");
            }
        }
        latencies.Sort();
        row.P50Ms = Percentile(latencies, 0.50);
        row.P95Ms = Percentile(latencies, 0.95);
        return row;
    }

    /// <summary>Nearest-rank percentile.</summary>
    public static long? Percentile(List<long> sorted, double p)
    {
        if (sorted.Count == 0) return null;
        int rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    public string ToText()
    {
        var c = CultureInfo.InvariantCulture;
        var width = Math.Max(By.Length, Rows.Select(r => r.Key.Length).DefaultIfEmpty(0).Max());
        width = Math.Clamp(width, 5, 48);
        var sb = new StringBuilder();
        void Line(string key, string calls, string errors, string input, string cached, string output, string cost, string p50, string p95) =>
            sb.Append(key.Length > width ? key[..(width - 1)] + "~" : key.PadRight(width))
              .Append(calls.PadLeft(8)).Append(errors.PadLeft(8)).Append(input.PadLeft(14)).Append(cached.PadLeft(12))
              .Append(output.PadLeft(12)).Append(cost.PadLeft(11)).Append(p50.PadLeft(8)).Append(p95.PadLeft(8)).Append('\n');

        string N(long n) => n.ToString("N0", c);
        void Row(ReportRow r) => Line(r.Key, N(r.Calls), N(r.Errors), N(r.Input), N(r.Cached), N(r.Output),
            FormatCost(r.Cost) + (r.Unpriced > 0 ? "*" : " "), FormatMs(r.P50Ms), FormatMs(r.P95Ms));

        Line(By, "calls", "errors", "input", "cached", "output", "cost ", "p50", "p95");
        foreach (var r in Rows) Row(r);
        if (Rows.Count > 1)
        {
            sb.Append(new string('-', width + 81)).Append('\n');
            Row(Total);
        }
        if (Total.Calls == 0) sb.Append("No calls in this range.\n");
        if (UnpricedModels.Count > 0)
            sb.Append($"\n* Not counted: no price for {string.Join(", ", UnpricedModels)}. Add them with --prices FILE.\n");
        return sb.ToString();
    }

    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            void Write(ReportRow r)
            {
                w.WriteStartObject();
                w.WriteString("key", r.Key);
                w.WriteNumber("calls", r.Calls);
                w.WriteNumber("errors", r.Errors);
                w.WriteNumber("input_tokens", r.Input);
                w.WriteNumber("cached_tokens", r.Cached);
                w.WriteNumber("output_tokens", r.Output);
                w.WriteNumber("cost_usd", Math.Round(r.Cost, 6));
                w.WriteNumber("unpriced_calls", r.Unpriced);
                if (r.P50Ms is long p50) w.WriteNumber("p50_ms", p50); else w.WriteNull("p50_ms");
                if (r.P95Ms is long p95) w.WriteNumber("p95_ms", p95); else w.WriteNull("p95_ms");
                w.WriteEndObject();
            }
            w.WriteStartObject();
            w.WriteString("by", By);
            w.WriteStartArray("rows");
            foreach (var r in Rows) Write(r);
            w.WriteEndArray();
            w.WritePropertyName("total");
            Write(Total);
            w.WriteStartArray("unpriced_models");
            foreach (var m in UnpricedModels) w.WriteStringValue(m);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    /// <summary>Dollars and cents, or two significant digits for amounts under a cent.</summary>
    public static string FormatCost(double cost)
    {
        if (cost == 0) return "$0";
        if (cost >= 0.01) return "$" + cost.ToString("N2", CultureInfo.InvariantCulture);
        int decimals = Math.Min(10, 1 - (int)Math.Floor(Math.Log10(cost)));
        return "$" + cost.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    public static string FormatMs(long? ms) =>
        ms is null ? "-" : ms < 1000 ? ms + "ms" : (ms.Value / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "s";
}
