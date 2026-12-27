using Kado.Data.Backup;
using Microsoft.Data.Sqlite;

namespace Kado.Data.Tests;

public sealed class UpdateSnapshotTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("kado-snapshot-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void スキーマが上がったときだけ写しから戻す(bool migrated, bool restored)
    {
        var path = Path.Combine(_dir, "data.db");
        using (var connection = CalendarDatabase.OpenFile(path).ConnectAndMigrate())
        {
            Run(connection, "CREATE TABLE memo(text TEXT); INSERT INTO memo VALUES ('前');");
            UpdateSnapshot.Take(connection, path);
            Run(connection, "UPDATE memo SET text = '後';");
            if (migrated) Run(connection, "PRAGMA user_version = 9999;");
        }

        Assert.Equal(restored, UpdateSnapshot.RestoreIfMigrated(path));

        using var after = CalendarDatabase.OpenFile(path).Connect();
        using var command = after.CreateCommand();
        command.CommandText = "SELECT text FROM memo;";
        Assert.Equal(restored ? "前" : "後", command.ExecuteScalar());
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
