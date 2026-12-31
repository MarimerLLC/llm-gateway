using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LlmGateway;

/// <param name="DailyTokens">Prompt and reply tokens per UTC day; 0 is no limit.</param>
public sealed record User(long Id, string Name, DateTimeOffset Created, DateTimeOffset? Expires, bool Disabled, int MaxConcurrent, long DailyTokens);

/// <param name="Status"><c>ok</c>, <c>cancelled</c> (the user stopped it), <c>error</c> or <c>timeout</c> (no place came free, so it never started).</param>
/// <param name="Estimated">The server never reported token counts, so these are worked out from the text's length.</param>
public sealed record UsageRecord(long UserId, DateTimeOffset Started, TimeSpan Duration, string Model,
    long PromptTokens, long CachedTokens, long CompletionTokens, bool Estimated, string Status, TimeSpan Waited = default);

/// <param name="Waited">Requests that had to wait for a place, including those that timed out.</param>
/// <param name="TimedOut">Requests refused after waiting. <c>Requests</c> leaves them out.</param>
public sealed record UsageTotal(string Name, long Requests, long PromptTokens, long CachedTokens, long CompletionTokens, long Cancelled, long Errors, long Estimated,
    long Waited = 0, long WaitedMilliseconds = 0, long TimedOut = 0);

/// <summary>
/// Users and usage in one SQLite file. Keys are stored only as SHA-256 hashes; a key is 256 random
/// bits, so a plain hash can't be reversed by guessing. Nothing a user sends or receives is stored.
/// </summary>
public sealed partial class Store
{
    private readonly string _connectionString;

    public Store(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 10, ForeignKeys = true }.ToString();
        using var db = Open();
        // WAL, so the command line can read and write while the gateway is serving.
        Execute(db, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS users (
                id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, key_hash BLOB NOT NULL UNIQUE,
                created INTEGER NOT NULL, expires INTEGER, disabled INTEGER NOT NULL DEFAULT 0,
                max_concurrent INTEGER NOT NULL, daily_tokens INTEGER NOT NULL) STRICT;
            CREATE TABLE IF NOT EXISTS usage (
                id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL REFERENCES users (id), started INTEGER NOT NULL,
                duration_ms INTEGER NOT NULL, model TEXT NOT NULL, prompt_tokens INTEGER NOT NULL, cached_tokens INTEGER NOT NULL,
                completion_tokens INTEGER NOT NULL, estimated INTEGER NOT NULL, status TEXT NOT NULL, waited_ms INTEGER NOT NULL) STRICT;
            CREATE INDEX IF NOT EXISTS usage_by_user ON usage (user_id, started);
            CREATE INDEX IF NOT EXISTS usage_by_time ON usage (started);
            """);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex NamePattern();

    /// <summary>Adds a user and returns their key, which can't be read again.</summary>
    public string AddUser(string name, DateTimeOffset? expires, int maxConcurrent, long dailyTokens)
    {
        if (!NamePattern().IsMatch(name))
            throw new ArgumentException("A name is 1 to 64 letters, digits, dots, dashes or underscores, starting with a letter or digit.");
        var key = NewKey();
        using var db = Open();
        try
        {
            Execute(db, "INSERT INTO users (name, key_hash, created, expires, max_concurrent, daily_tokens) VALUES ($name, $hash, $now, $expires, $max, $daily)",
                ("$name", name), ("$hash", Hash(key)), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$expires", expires?.ToUnixTimeMilliseconds()), ("$max", maxConcurrent), ("$daily", dailyTokens));
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19)
        {
            throw new ArgumentException($"There is already a user named '{name}'.");
        }
        return key;
    }

    /// <summary>Replaces a user's key; the old one stops working at once.</summary>
    public string RotateKey(string name)
    {
        var key = NewKey();
        Change(name, "key_hash = $value", Hash(key));
        return key;
    }

    public void SetDisabled(string name, bool disabled) => Change(name, "disabled = $value", disabled ? 1 : 0);

    public void SetExpires(string name, DateTimeOffset? expires) => Change(name, "expires = $value", expires?.ToUnixTimeMilliseconds());

    public void SetMaxConcurrent(string name, int value) => Change(name, "max_concurrent = $value", value);

    public void SetDailyTokens(string name, long value) => Change(name, "daily_tokens = $value", value);

    /// <summary>The user a key belongs to, whatever their state, or null.</summary>
    public User? FindByKey(string key) => Users("WHERE key_hash = $hash", ("$hash", Hash(key))).FirstOrDefault();

    public User? FindByName(string name) => Users("WHERE name = $name", ("$name", name)).FirstOrDefault();

    public IReadOnlyList<User> Users() => Users("ORDER BY name");

    public void Record(UsageRecord r)
    {
        using var db = Open();
        Execute(db, """
            INSERT INTO usage (user_id, started, duration_ms, model, prompt_tokens, cached_tokens, completion_tokens, estimated, status, waited_ms)
            VALUES ($user, $started, $duration, $model, $prompt, $cached, $completion, $estimated, $status, $waited)
            """,
            ("$user", r.UserId), ("$started", r.Started.ToUnixTimeMilliseconds()), ("$duration", (long)r.Duration.TotalMilliseconds), ("$model", r.Model),
            ("$prompt", r.PromptTokens), ("$cached", r.CachedTokens), ("$completion", r.CompletionTokens), ("$estimated", r.Estimated ? 1 : 0), ("$status", r.Status),
            ("$waited", (long)r.Waited.TotalMilliseconds));
    }

    public long TokensSince(long userId, DateTimeOffset since)
    {
        using var db = Open();
        using var command = Command(db, "SELECT COALESCE(SUM(prompt_tokens + completion_tokens), 0) FROM usage WHERE user_id = $user AND started >= $since",
            ("$user", userId), ("$since", since.ToUnixTimeMilliseconds()));
        return (long)command.ExecuteScalar()!;
    }

    public IReadOnlyList<UsageTotal> Totals(DateTimeOffset from, DateTimeOffset to)
    {
        using var db = Open();
        using var command = Command(db, """
            SELECT u.name, SUM(status <> 'timeout'), SUM(prompt_tokens), SUM(cached_tokens), SUM(completion_tokens),
                   SUM(status = 'cancelled'), SUM(status = 'error'), SUM(estimated),
                   SUM(waited_ms > 0), SUM(waited_ms), SUM(status = 'timeout')
            FROM usage JOIN users u ON u.id = user_id WHERE started >= $from AND started < $to GROUP BY u.id ORDER BY u.name
            """, ("$from", from.ToUnixTimeMilliseconds()), ("$to", to.ToUnixTimeMilliseconds()));
        using var reader = command.ExecuteReader();
        var totals = new List<UsageTotal>();
        while (reader.Read())
            totals.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7),
                reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10)));
        return totals;
    }

    /// <summary>Deletes usage from before <paramref name="before"/> and returns how many records went.</summary>
    public int DeleteUsage(DateTimeOffset before)
    {
        using var db = Open();
        return Execute(db, "DELETE FROM usage WHERE started < $before", ("$before", before.ToUnixTimeMilliseconds()));
    }

    private static string NewKey() => "gw-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    private void Change(string name, string assignment, object? value)
    {
        using var db = Open();
        if (Execute(db, $"UPDATE users SET {assignment} WHERE name = $name", ("$name", name), ("$value", value)) == 0)
            throw new ArgumentException($"There is no user named '{name}'.");
    }

    private List<User> Users(string clause, params (string, object?)[] parameters)
    {
        using var db = Open();
        using var command = Command(db, $"SELECT id, name, created, expires, disabled, max_concurrent, daily_tokens FROM users {clause}", parameters);
        using var reader = command.ExecuteReader();
        var users = new List<User>();
        while (reader.Read())
            users.Add(new(reader.GetInt64(0), reader.GetString(1), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                reader.IsDBNull(3) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)), reader.GetInt64(4) != 0, reader.GetInt32(5), reader.GetInt64(6)));
        return users;
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    private static int Execute(SqliteConnection db, string sql, params (string, object?)[] parameters)
    {
        using var command = Command(db, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
