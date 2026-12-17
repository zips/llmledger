using System.Globalization;
using System.Reflection;
using LlmLedger;

return Cli.Run(args);

static class Cli
{
    const string Usage = """
        Usage: llmledger COMMAND [options]

        Records every LLM API call that goes through it, and tells you what they cost.

          serve               run the proxy; point your app's base URL at it
            --port N            port to listen on (4040)
            --host HOST         address to listen on (127.0.0.1; 0.0.0.0 for every interface)
            --upstream URL      where OpenAI-style requests go (https://api.openai.com)
                                e.g. http://localhost:11434 for Ollama, https://openrouter.ai/api
            --anthropic URL     where /v1/messages requests go (https://api.anthropic.com)
            --log FILE          the ledger to append to (llmledger.jsonl)
            --daily-budget USD  answer 429 once this much was spent today (UTC)
            --log-bodies        also keep prompts and replies in the ledger (off: only counts)
            --no-stream-usage   don't ask for usage in streamed chat completions

          report [FILE]       spend and tokens from a ledger (llmledger.jsonl)
            --by FIELD          model, day, tag, key, endpoint or status (model)
            --since DATE        from this day, YYYY-MM-DD (UTC)
            --until DATE        to this day, inclusive
            --json              print JSON

          prices              list the prices used for costs

          --prices FILE       add or override prices (USD per million tokens), for any command

        Tag calls by app or feature with an X-Ledger-Tag header, or with a base URL like
        http://localhost:4040/t/my-app/v1 when a tool only lets you set the URL.

        """;

    public static int Run(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                Console.Write(Usage);
                return args.Length == 0 ? 2 : 0;
            }
            if (args[0] is "--version" or "version")
            {
                var version = typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
                Console.WriteLine("llmledger " + version.Split('+')[0]);
                return 0;
            }
            var options = Parse(args[1..]);
            var prices = PriceTable.BuiltIn();
            if (options.TryGetValue("prices", out var pricePath))
            {
                if (!File.Exists(pricePath)) throw new UsageError($"no such price file: {pricePath}");
                prices.Add(File.ReadAllText(pricePath), pricePath);
            }
            return args[0] switch
            {
                "serve" => Serve(options, prices),
                "report" => ShowReport(options, prices),
                "prices" => ShowPrices(prices),
                _ => throw new UsageError($"unknown command {args[0]} (see llmledger --help)"),
            };
        }
        catch (UsageError e)
        {
            Console.Error.WriteLine("llmledger: " + e.Message);
            return 2;
        }
        catch (PriceError e)
        {
            Console.Error.WriteLine("llmledger: " + e.Message);
            return 2;
        }
    }

    sealed class UsageError(string message) : Exception(message);

    static readonly HashSet<string> Flags = ["json", "log-bodies", "no-stream-usage"];
    static readonly HashSet<string> Valued = ["port", "host", "upstream", "anthropic", "log", "daily-budget", "by", "since", "until", "prices"];

    static Dictionary<string, string> Parse(string[] args)
    {
        var options = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (options.ContainsKey("file")) throw new UsageError($"one file only; {arg} is one too many");
                options["file"] = arg;
                continue;
            }
            var name = arg[2..];
            string? inline = null;
            int eq = name.IndexOf('=');
            if (eq >= 0) { inline = name[(eq + 1)..]; name = name[..eq]; }
            if (Flags.Contains(name)) options[name] = "true";
            else if (Valued.Contains(name))
            {
                var value = inline ?? (i + 1 < args.Length ? args[++i] : throw new UsageError($"--{name} needs a value"));
                options[name] = value;
            }
            else throw new UsageError($"unknown option {arg} (see llmledger --help)");
        }
        return options;
    }

    static Uri Url(string value, string name) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri : throw new UsageError($"--{name} must be an http or https URL");

    static DateOnly Day(string value, string name) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day : throw new UsageError($"--{name} must be a date like 2026-12-01");

    static int Serve(Dictionary<string, string> o, PriceTable prices)
    {
        var options = new ProxyOptions
        {
            Host = o.GetValueOrDefault("host", "127.0.0.1"),
            LogPath = o.GetValueOrDefault("log", "llmledger.jsonl"),
            LogBodies = o.ContainsKey("log-bodies"),
            StreamUsage = !o.ContainsKey("no-stream-usage"),
        };
        if (o.TryGetValue("port", out var port))
            options.Port = int.TryParse(port, out var p) && p is > 0 and < 65536 ? p : throw new UsageError("--port must be a port number");
        if (o.TryGetValue("upstream", out var upstream)) options.Upstream = Url(upstream, "upstream");
        if (o.TryGetValue("anthropic", out var anthropic)) options.Anthropic = Url(anthropic, "anthropic");
        if (o.TryGetValue("daily-budget", out var budget))
            options.DailyBudget = double.TryParse(budget, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && b > 0
                ? b : throw new UsageError("--daily-budget must be an amount in USD, like 20");

        using var proxy = new Proxy(options, prices);
        try { proxy.Start(); }
        catch (System.Net.HttpListenerException e)
        {
            Console.Error.WriteLine($"llmledger: could not listen on {options.Host}:{options.Port}: {e.Message}");
            return 1;
        }
        var shown = options.Host is "0.0.0.0" or "+" or "*" ? "localhost" : options.Host;
        Console.WriteLine($"llmledger is recording calls to {Path.GetFullPath(options.LogPath)}");
        Console.WriteLine($"  OpenAI-style base URL:  http://{shown}:{options.Port}/v1   -> {options.Upstream}");
        Console.WriteLine($"  Anthropic base URL:     http://{shown}:{options.Port}        -> {options.Anthropic}");
        if (options.DailyBudget is double d)
            Console.WriteLine($"  Daily budget: ${d:0.00}, ${proxy.SpentToday:0.00} spent so far today (UTC)");
        Console.WriteLine("Press Ctrl+C to stop.");

        var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();
        stop.Wait();
        return 0;
    }

    static int ShowReport(Dictionary<string, string> o, PriceTable prices)
    {
        var path = o.GetValueOrDefault("file", "llmledger.jsonl");
        if (!File.Exists(path)) throw new UsageError($"no ledger at {path} (run llmledger serve first, or give the file)");
        var options = new ReportOptions
        {
            By = o.GetValueOrDefault("by", "model"),
            Json = o.ContainsKey("json"),
            Since = o.TryGetValue("since", out var since) ? Day(since, "since") : null,
            Until = o.TryGetValue("until", out var until) ? Day(until, "until") : null,
        };
        if (!Report.Groupings.Contains(options.By))
            throw new UsageError($"--by must be one of {string.Join(", ", Report.Groupings)}");
        var records = LedgerReader.Read(path, out var skipped);
        var report = Report.Build(records, prices, options);
        Console.Write(options.Json ? report.ToJson() : report.ToText());
        if (skipped > 0) Console.Error.WriteLine($"llmledger: skipped {skipped} line(s) that are not ledger records");
        return 0;
    }

    static int ShowPrices(PriceTable prices)
    {
        var c = CultureInfo.InvariantCulture;
        string P(double? v) => v is double x ? "$" + x.ToString("0.00###", c) : "-";
        Console.WriteLine($"USD per million tokens{(prices.Updated is null ? "" : ", prices as of " + prices.Updated)}. Check your provider's page; override with --prices.\n");
        Console.WriteLine($"{"model",-24}{"input",10}{"cached",10}{"cache write",13}{"output",10}");
        foreach (var (name, price) in prices.Models.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            var r = price.Base;
            Console.WriteLine($"{name,-24}{P(r.Input),10}{P(r.Cached),10}{P(r.CacheWrite),13}{P(r.Output),10}"
                + (price.Above is not null ? $"  (higher above {price.AboveTokens:N0} prompt tokens)" : ""));
        }
        return 0;
    }
}
