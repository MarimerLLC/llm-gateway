using Microsoft.Data.Sqlite;

namespace LlmGateway.Tests;

[TestClass]
public sealed class CommandLineTests
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"llm-gateway-{Guid.NewGuid():N}.db");
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    private int Run(string command) => CommandLine.Run(command.Split(' ', StringSplitOptions.RemoveEmptyEntries), () => new Store(_path), _output, _error);

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in (string[])["", "-wal", "-shm"])
            File.Delete(_path + suffix);
    }

    [TestMethod]
    public void AUserIsAddedWithTheirLimits_AndTheKeyIsNotStored()
    {
        Assert.AreEqual(0, Run("user add ann --expires 2099-01-31 --concurrent 3 --daily-tokens 500"));
        var key = _output.ToString().Split(["Key for ann: ", "\n"], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        var store = new Store(_path);
        var user = store.FindByKey(key)!;
        Assert.AreEqual(("ann", 3, 500L), (user.Name, user.MaxConcurrent, user.DailyTokens));
        Assert.AreEqual(new DateTimeOffset(2099, 1, 31, 0, 0, 0, TimeSpan.Zero), user.Expires);
        SqliteConnection.ClearAllPools();
        Assert.DoesNotContain(key[3..], System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(_path)));
    }

    [TestMethod]
    [DataRow("user add ann")]                       // taken, whatever its case
    [DataRow("user add ANN")]
    [DataRow("user add b;d")]
    [DataRow("user add bob --expires tomorrow")]
    [DataRow("user add bob --concurrent -1")]
    [DataRow("user add bob --concurrent 99999999999")]
    [DataRow("user add bob --concurrent")]
    [DataRow("user add bob --admin 1")]
    [DataRow("user set ann --concurrent 9 --daily-tokens x")]
    [DataRow("user rotate nobody")]
    [DataRow("usage --month 2027")]
    public void AMistakeIsExplainedAndChangesNothing(string command)
    {
        Run("user add ann");
        Assert.AreEqual(1, Run(command));
        Assert.AreNotEqual("", _error.ToString());
        var user = new Store(_path).Users().Single();
        Assert.AreEqual(("ann", 2), (user.Name, user.MaxConcurrent));
    }

    [TestMethod]
    public void ADatabaseThatCantBeOpenedIsExplained()
    {
        Assert.AreEqual(1, CommandLine.Run(["user", "list"], () => new Store(Path.Combine(_path, "missing", "x.db")), _output, _error));
        StringAssert.StartsWith(_error.ToString(), "Can't use the database");
    }

    [TestMethod]
    public void SetChangesOnlyWhatIsNamed()
    {
        Run("user add ann --expires 2099-01-31 --concurrent 3 --daily-tokens 500");
        Assert.AreEqual(0, Run("user set ann --daily-tokens 7"));
        var user = new Store(_path).FindByName("ann")!;
        Assert.AreEqual((3, 7L, true), (user.MaxConcurrent, user.DailyTokens, user.Expires is not null));
        Assert.AreEqual(0, Run("user set ann --expires never"));
        Assert.IsNull(new Store(_path).FindByName("ann")!.Expires);
    }

    [TestMethod]
    public void UsageIsTotalledByMonth_AndOldRecordsCanGo()
    {
        Run("user add ann");
        var store = new Store(_path);
        var id = store.FindByName("ann")!.Id;
        DateTimeOffset At(string text) => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        store.Record(new(id, At("2026-11-30T23:59:59Z"), default, "m1", 1000, 0, 1, false, "ok"));
        store.Record(new(id, At("2026-12-01T00:00:00Z"), default, "m1", 20, 5, 3, false, "ok"));
        store.Record(new(id, At("2026-12-31T23:59:59Z"), default, "m1", 30, 0, 4, true, "cancelled"));
        Assert.AreEqual(new UsageTotal("ann", 2, 50, 5, 7, 1, 0, 1), store.Totals(At("2026-12-01T00:00:00Z"), At("2027-01-01T00:00:00Z")).Single());
        Assert.AreEqual(0, Run("usage --month 2026-12"));
        StringAssert.Contains(_output.ToString(), "estimates");
        Assert.AreEqual(1, store.DeleteUsage(At("2026-12-01T00:00:00Z")));
    }
}
