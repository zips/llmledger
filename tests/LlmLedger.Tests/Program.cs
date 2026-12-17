// A small test runner with no dependencies: every public static method returning Task in a
// class whose name ends in "Tests" is a test. Run with: dotnet run --project tests/LlmLedger.Tests
using System.Diagnostics;
using System.Reflection;

var filter = args.FirstOrDefault();
var tests = typeof(Check).Assembly.GetTypes()
    .Where(t => t.Name.EndsWith("Tests", StringComparison.Ordinal))
    .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.ReturnType == typeof(Task)))
    .Where(m => filter is null || $"{m.DeclaringType!.Name}.{m.Name}".Contains(filter, StringComparison.OrdinalIgnoreCase))
    .OrderBy(m => m.DeclaringType!.Name).ThenBy(m => m.Name)
    .ToList();

int failed = 0;
var clock = Stopwatch.StartNew();
foreach (var test in tests)
{
    var name = $"{test.DeclaringType!.Name}.{test.Name}";
    try
    {
        var run = (Task)test.Invoke(null, null)!;
        if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30))) != run) throw new TimeoutException("took over 30 s");
        await run;
        Console.WriteLine($"ok    {name}");
    }
    catch (Exception e)
    {
        failed++;
        var error = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
        Console.WriteLine($"FAIL  {name}\n      {error.GetType().Name}: {error.Message.Replace("\n", "\n      ")}");
    }
}
Console.WriteLine($"\n{tests.Count - failed} passed, {failed} failed in {clock.Elapsed.TotalSeconds:0.0} s");
return failed == 0 && tests.Count > 0 ? 0 : 1;

public static class Check
{
    public static void Equal<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{(what.Length > 0 ? what + ": " : "")}expected {Show(expected)}, got {Show(actual)}");
    }

    public static void Near(double expected, double? actual, string what = "")
    {
        if (actual is null || Math.Abs(expected - actual.Value) > 1e-9)
            throw new Exception($"{(what.Length > 0 ? what + ": " : "")}expected {expected}, got {Show(actual)}");
    }

    public static void True(bool condition, string what)
    {
        if (!condition) throw new Exception(what);
    }

    public static void Contains(string needle, string? haystack, string what = "")
    {
        if (haystack is null || !haystack.Contains(needle, StringComparison.Ordinal))
            throw new Exception($"{(what.Length > 0 ? what + ": " : "")}expected to find {Show(needle)} in {Show(haystack)}");
    }

    public static void Throws<E>(Action action, string? messagePart = null) where E : Exception
    {
        try { action(); }
        catch (E e)
        {
            if (messagePart is not null) Contains(messagePart, e.Message, "error message");
            return;
        }
        throw new Exception($"expected {typeof(E).Name}");
    }

    static string Show(object? value) => value switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        _ => value.ToString() ?? "",
    };
}
