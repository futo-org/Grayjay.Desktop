using Grayjay.ClientServer.Constants;
using Grayjay.ClientServer.Database;
using Grayjay.ClientServer.Database.Indexes;
using Microsoft.Data.Sqlite;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class EnsureTableIndexTests
{
    [TestMethod]
    public void EnsureTableCreatesTheTableAndTheIndexesItIsGiven()
    {
        RequireIsolatedDataDirectory();
        var table = UniqueTable();

        new DatabaseConnection().EnsureTable<TestIndex>(table, indexes: new List<string> { nameof(TestIndex.String), nameof(TestIndex.Integer) });

        using var connection = OpenTestDatabase();
        Assert.IsTrue(TableExists(connection, table));
        CollectionAssert.AreEquivalent(
            new[] { $"{table}_{nameof(TestIndex.String)}", $"{table}_{nameof(TestIndex.Integer)}" },
            IndexNames(connection, table));
        Assert.AreEqual(nameof(TestIndex.String), IndexedColumn(connection, $"{table}_{nameof(TestIndex.String)}"));
        Assert.AreEqual(nameof(TestIndex.Integer), IndexedColumn(connection, $"{table}_{nameof(TestIndex.Integer)}"));
    }

    [TestMethod]
    public void EnsureTableWithoutIndexesCreatesOnlyTheTable()
    {
        RequireIsolatedDataDirectory();
        var table = UniqueTable();

        new DatabaseConnection().EnsureTable<TestIndex>(table);

        using var connection = OpenTestDatabase();
        Assert.IsTrue(TableExists(connection, table));
        CollectionAssert.AreEquivalent(Array.Empty<string>(), IndexNames(connection, table));
    }

    [TestMethod]
    public void IndexesAreRecreatedWhenABrokenTableIsRebuilt()
    {
        RequireIsolatedDataDirectory();
        var table = UniqueTable();
        using (var connection = OpenTestDatabase())
        {
            Execute(connection, $"CREATE TABLE \"{table}\" (\"ID\" INTEGER PRIMARY KEY AUTOINCREMENT, \"Integer\" TEXT, \"String\" TEXT, \"Serialized\" BLOB)");
            Execute(connection, $"CREATE INDEX \"{table}_String\" ON \"{table}\" (\"String\")");
        }

        new DatabaseConnection().EnsureTable<TestIndex>(table, indexes: new List<string> { nameof(TestIndex.String) });

        using var check = OpenTestDatabase();
        Assert.AreEqual("INTEGER", ColumnType(check, table, nameof(TestIndex.Integer)), "the table with the wrong column type was not rebuilt");
        CollectionAssert.AreEquivalent(new[] { $"{table}_{nameof(TestIndex.String)}" }, IndexNames(check, table));
    }

    [TestMethod]
    public void SubscriptionCacheQueriesUseItsIndexes()
    {
        RequireIsolatedDataDirectory();
        var table = DBSubscriptionCacheIndex.TABLE_NAME;

        // Same call as StateApp.Startup
        new DatabaseConnection().EnsureTable<DBSubscriptionCacheIndex>(table, indexes: DBSubscriptionCacheIndex.INDEXES);

        using var connection = OpenTestDatabase();
        CollectionAssert.AreEquivalent(
            new[] { $"{table}_Url", $"{table}_ChannelUrl", $"{table}_DateTime" },
            IndexNames(connection, table));
        StringAssert.Contains(QueryPlan(connection, $"SELECT ID FROM {table} WHERE Url = 'x'"), $"{table}_Url");
        StringAssert.Contains(QueryPlan(connection, $"SELECT ID FROM {table} WHERE ChannelUrl = 'x' ORDER BY DateTime DESC"), $"{table}_ChannelUrl");
        StringAssert.Contains(QueryPlan(connection, $"SELECT ID FROM {table} WHERE DateTime > 0"), $"{table}_DateTime");
    }

    // XDG_DATA_HOME=~/.local/share would also satisfy a prefix check, so the data directory must sit under the temp directory.
    // The existence check comes first because reading Directories.Base creates the fallback profile directory.
    private static void RequireIsolatedDataDirectory()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var isolated = OperatingSystem.IsLinux()
            && !string.IsNullOrEmpty(dataHome)
            && Path.GetFullPath(dataHome).StartsWith(Path.GetFullPath(Path.GetTempPath()))
            && Directory.Exists(dataHome)
            && Path.GetFullPath(Directories.Base) == Path.Combine(Path.GetFullPath(dataHome), "Grayjay");
        if (!isolated)
        {
            Assert.Inconclusive("Run with XDG_DATA_HOME set to a new directory under the temp directory so the app database is isolated.");
        }
    }

    private static string UniqueTable() => "indexTest" + Guid.NewGuid().ToString("N");

    private static SqliteConnection OpenTestDatabase()
    {
        var connection = new SqliteConnection($"Data Source={Path.Combine(Directories.Base, "database.db")}");
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> ReadStrings(SqliteConnection connection, string sql, int column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(column));
        }
        return values;
    }

    private static bool TableExists(SqliteConnection connection, string table)
        => ReadStrings(connection, $"SELECT name FROM sqlite_master WHERE type = 'table' AND name = '{table}'", 0).Count == 1;

    private static List<string> IndexNames(SqliteConnection connection, string table)
        => ReadStrings(connection, $"SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = '{table}' AND sql IS NOT NULL", 0);

    private static string IndexedColumn(SqliteConnection connection, string index)
        => ReadStrings(connection, $"SELECT name FROM pragma_index_info('{index}')", 0).Single();

    private static string ColumnType(SqliteConnection connection, string table, string column)
        => ReadStrings(connection, $"SELECT type FROM pragma_table_info('{table}') WHERE name = '{column}'", 0).Single();

    private static string QueryPlan(SqliteConnection connection, string sql)
        => string.Join("\n", ReadStrings(connection, $"EXPLAIN QUERY PLAN {sql}", 3));
}
