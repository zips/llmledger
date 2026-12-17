using System.Text.Json.Nodes;

namespace LlmLedger;

/// <summary>Prices in USD per million tokens. Missing cache prices fall back to the input price.</summary>
public sealed class Rate
{
    public double Input;
    public double Output;
    public double? Cached;
    public double? CacheWrite;
    public double? CacheWrite1h;

    public double Cost(Usage u) =>
        (u.Input * Input
         + u.Cached * (Cached ?? Input)
         + u.CacheWrite * (CacheWrite ?? Input)
         + u.CacheWrite1h * (CacheWrite1h ?? CacheWrite ?? Input)
         + u.Output * Output) / 1_000_000;
}

/// <summary>A model's price, with an optional higher rate for long prompts.</summary>
public sealed class Price
{
    public Rate Base = new();
    /// <summary>Prompts with more than this many input tokens are billed at <see cref="Above"/>.</summary>
    public long? AboveTokens;
    public Rate? Above;

    public double Cost(Usage u) =>
        (Above is not null && AboveTokens is long limit && u.PromptTotal > limit ? Above : Base).Cost(u);
}

public sealed class PriceError(string message) : Exception(message);

/// <summary>The price list: the built-in one, optionally extended or overridden by a file.</summary>
public sealed class PriceTable
{
    public Dictionary<string, Price> Models { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Updated { get; private set; }

    public static PriceTable BuiltIn()
    {
        using var stream = typeof(PriceTable).Assembly.GetManifestResourceStream("prices.json")
            ?? throw new InvalidOperationException("the built-in price list is missing");
        using var reader = new StreamReader(stream);
        var table = new PriceTable();
        table.Add(reader.ReadToEnd(), "the built-in price list");
        return table;
    }

    /// <summary>Adds or replaces models from a price file. A file may also be a bare map of models.</summary>
    public void Add(string json, string source)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (Exception e) { throw new PriceError($"{source} is not valid JSON: {e.Message}"); }
        if (root is not JsonObject obj) throw new PriceError($"{source} should be a JSON object");
        if (Json.Str(obj["updated"]) is string updated) Updated = updated;
        var models = obj["models"] as JsonObject ?? obj;
        foreach (var (name, node) in models)
        {
            if (models == obj && name is "note" or "updated" or "sources") continue;
            if (node is not JsonObject entry) throw new PriceError($"{source}: the price of {name} should be an object");
            var price = new Price { Base = ReadRate(entry, name, source) };
            if (entry["above"] is JsonObject above)
            {
                price.AboveTokens = Json.Long(above, "tokens")
                    ?? throw new PriceError($"{source}: {name}.above needs \"tokens\", the prompt size where it starts");
                price.Above = ReadRate(above, name + ".above", source);
            }
            Models[name] = price;
        }
    }

    static Rate ReadRate(JsonObject o, string name, string source) => new()
    {
        Input = Json.Double(o, "input") ?? throw new PriceError($"{source}: {name} needs an \"input\" price"),
        Output = Json.Double(o, "output") ?? throw new PriceError($"{source}: {name} needs an \"output\" price"),
        Cached = Json.Double(o, "cached"),
        CacheWrite = Json.Double(o, "cache_write"),
        CacheWrite1h = Json.Double(o, "cache_write_1h"),
    };

    // What may follow a listed name: a release date or "latest", as in gpt-6.2-sol-2026-11-20,
    // claude-haiku-4-5-20251001 or claude-opus-4-1@20250805. Anything else (-mini, -pro, -6) is a
    // different model with a different price, so it gets no price rather than a wrong one.
    static readonly System.Text.RegularExpressions.Regex Suffix =
        new(@"^[-@](\d{4}-\d{2}-\d{2}|\d{8}|latest|v\d+(:\d+)?)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Finds the price for a model name as the API reports it: the exact name, or a listed name
    /// followed by a release date. Provider prefixes such as "openai/" (OpenRouter) are ignored.
    /// </summary>
    public (string Name, Price Price)? Find(string? model)
    {
        if (string.IsNullOrEmpty(model)) return null;
        if (Models.TryGetValue(model, out var exact))
            return (Models.Keys.First(k => string.Equals(k, model, StringComparison.OrdinalIgnoreCase)), exact);
        string? best = null;
        foreach (var name in Models.Keys)
        {
            if (model.Length > name.Length && model.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                && Suffix.IsMatch(model[name.Length..])
                && (best is null || name.Length > best.Length))
                best = name;
        }
        if (best is not null) return (best, Models[best]);
        int slash = model.LastIndexOf('/');
        return slash >= 0 && slash < model.Length - 1 ? Find(model[(slash + 1)..]) : null;
    }

    /// <summary>The cost of a call in USD, or null when the model has no price.</summary>
    public double? Cost(string? model, Usage usage) => Find(model)?.Price.Cost(usage);
}
