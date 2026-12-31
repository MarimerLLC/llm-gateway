using System.Globalization;
using Microsoft.Data.Sqlite;

namespace LlmGateway;

/// <summary>Manages users and reports usage. There is deliberately no way to do this over the network.</summary>
public static class CommandLine
{
    private const string Help = """
        Usage: llm-gateway [command]     (no command: run the gateway)

          user add <name> [options]      add a user and show their key, once
          user set <name> <options>      change a user's expiry or limits
          user rotate <name>             replace a user's key; the old one stops working at once
          user disable <name>            refuse a user's key
          user enable <name>             accept it again
          user list                      show every user
          usage [--days <n>]             tokens by user over the last n days (default 30)
          usage --month <yyyy-MM>        tokens by user in one month (UTC)

        Options:
          --expires <yyyy-MM-dd|never>   the key stops working at the start of this day, UTC
          --concurrent <n>               requests at once (default 2; 0 is no limit)
          --daily-tokens <n>             prompt and reply tokens per UTC day (default 0, no limit)
        """;

    public static int Run(string[] args, Func<Store> open, TextWriter output, TextWriter error)
    {
        try
        {
            switch (args)
            {
                case ["user", "add", var name, .. var rest]:
                {
                    var o = Options(rest, "--expires", "--concurrent", "--daily-tokens");
                    var key = open().AddUser(name, Date(o), (int)Number(o, "--concurrent", 2), Number(o, "--daily-tokens", 0));
                    ShowKey(output, name, key);
                    return 0;
                }
                case ["user", "set", var name, .. var rest] when rest.Length > 0:
                {
                    var o = Options(rest, "--expires", "--concurrent", "--daily-tokens");
                    // Read them all first, so a mistake in one changes nothing.
                    var (expires, concurrent, daily) = (Date(o), (int)Number(o, "--concurrent", 0), Number(o, "--daily-tokens", 0));
                    var store = open();
                    if (o.ContainsKey("--expires")) store.SetExpires(name, expires);
                    if (o.ContainsKey("--concurrent")) store.SetMaxConcurrent(name, concurrent);
                    if (o.ContainsKey("--daily-tokens")) store.SetDailyTokens(name, daily);
                    output.WriteLine($"Changed {name}.");
                    return 0;
                }
                case ["user", "rotate", var name]:
                    ShowKey(output, name, open().RotateKey(name));
                    return 0;
                case ["user", "disable", var name]:
                    open().SetDisabled(name, true);
                    output.WriteLine($"Disabled {name}. Requests already running will finish.");
                    return 0;
                case ["user", "enable", var name]:
                    open().SetDisabled(name, false);
                    output.WriteLine($"Enabled {name}.");
                    return 0;
                case ["user", "list"]:
                    ListUsers(open(), output);
                    return 0;
                case ["usage", .. var rest]:
                    ShowUsage(open(), Options(rest, "--days", "--month"), output);
                    return 0;
                case ["help" or "--help" or "-h"]:
                    output.WriteLine(Help);
                    return 0;
                default:
                    error.WriteLine(Help);
                    return 2;
            }
        }
        catch (ArgumentException e)
        {
            error.WriteLine(e.Message);
            return 1;
        }
        catch (SqliteException e)
        {
            error.WriteLine($"Can't use the database: {e.Message}");
            return 1;
        }
    }

    private static void ShowKey(TextWriter output, string name, string key)
    {
        output.WriteLine($"Key for {name}: {key}");
        output.WriteLine("Copy it now: only a hash is stored, so it can't be shown again.");
    }

    private static void ListUsers(Store store, TextWriter output)
    {
        output.WriteLine($"{"Name",-24} {"State",-9} {"Expires",-11} {"At once",7} {"Tokens/day",13}");
        foreach (var u in store.Users())
        {
            var state = u.Disabled ? "disabled" : u.Expires <= DateTimeOffset.UtcNow ? "expired" : "active";
            output.WriteLine($"{u.Name,-24} {state,-9} {u.Expires?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "never",-11} {Limit(u.MaxConcurrent),7} {Limit(u.DailyTokens),13}");
        }

        static string Limit(long value) => value == 0 ? "no limit" : value.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static void ShowUsage(Store store, Dictionary<string, string> o, TextWriter output)
    {
        DateTimeOffset from, to;
        if (o.TryGetValue("--month", out var month))
        {
            if (o.ContainsKey("--days"))
                throw new ArgumentException("Use --days or --month, not both.");
            if (!DateTimeOffset.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out from))
                throw new ArgumentException("--month needs a month such as 2027-01.");
            to = from.AddMonths(1);
        }
        else
        {
            to = DateTimeOffset.UtcNow.AddMinutes(1);
            from = to.AddDays(-Math.Clamp(Number(o, "--days", 30), 1, 36500));
        }
        var totals = store.Totals(from, to);
        if (totals.Count == 0)
        {
            output.WriteLine("No usage in that time.");
            return;
        }
        output.WriteLine($"{"Name",-24} {"Requests",9} {"Prompt",14} {"Cached",14} {"Reply",12} {"Cancelled",9} {"Errors",7} {"Waited",7} {"Avg wait",8} {"Timed out",9}");
        foreach (var t in totals)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{t.Name,-24} {t.Requests,9:N0} {t.PromptTokens,14:N0} {t.CachedTokens,14:N0} {t.CompletionTokens,12:N0} {t.Cancelled,9:N0} {t.Errors,7:N0} {t.Waited,7:N0} {(t.Waited == 0 ? 0 : t.WaitedMilliseconds / 1000.0 / t.Waited),6:N1} s {t.TimedOut,9:N0}"));
        if (totals.Sum(t => t.Estimated) is > 0 and var estimated)
            output.WriteLine($"{estimated} of these ended before the server counted them; their tokens are estimates.");
    }

    private static Dictionary<string, string> Options(string[] args, params string[] known)
    {
        var options = new Dictionary<string, string>();
        for (var i = 0; i < args.Length; i += 2)
        {
            if (!known.Contains(args[i]))
                throw new ArgumentException($"Unknown option '{args[i]}'. Options here: {string.Join(", ", known)}.");
            if (i + 1 == args.Length)
                throw new ArgumentException($"{args[i]} needs a value.");
            if (!options.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException($"{args[i]} is given twice.");
        }
        return options;
    }

    private static long Number(Dictionary<string, string> o, string name, long unset) =>
        !o.TryGetValue(name, out var text) ? unset
        : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && (name != "--concurrent" || value <= 1000) ? value
        : throw new ArgumentException($"{name} needs a whole number, 0 or more{(name == "--concurrent" ? " and at most 1000" : "")}.");

    private static DateTimeOffset? Date(Dictionary<string, string> o) =>
        !o.TryGetValue("--expires", out var text) || text == "never" ? null
        : DateTimeOffset.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date
        : throw new ArgumentException("--expires needs a date such as 2027-06-30, or never.");
}
