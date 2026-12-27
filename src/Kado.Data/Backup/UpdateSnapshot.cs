using Kado.Data.Migrations;
using Microsoft.Data.Sqlite;

namespace Kado.Data.Backup;

/// <summary>
/// 更新で新しい版を起動する前の、データベースの写し。
/// <para>
/// 新しい版がスキーマを上げたあとで起動に失敗すると、元の版へ戻しても開けなくなる。
/// その場合だけ、写しから戻す。
/// </para>
/// </summary>
public static class UpdateSnapshot
{
    public static string PathFor(string databasePath) => databasePath + ".before-update";

    /// <summary>写しを取る。取れなければ例外（更新を始めない）。</summary>
    public static void Take(SqliteConnection connection, string databasePath) =>
        DatabaseBackup.SaveTo(connection, PathFor(databasePath));

    /// <summary>
    /// この版で開けないスキーマに上がっていたら、写しから戻す。接続を閉じてから呼ぶ。
    /// </summary>
    /// <returns>戻したら true。</returns>
    public static bool RestoreIfMigrated(string databasePath, int? supportedVersion = null)
    {
        var snapshot = PathFor(databasePath);
        if (!File.Exists(snapshot)) return false;

        SqliteConnection.ClearAllPools();

        int found;
        var builder = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false };
        using (var connection = new SqliteConnection(builder.ConnectionString))
        {
            connection.Open();
            found = DatabaseMigrator.GetVersion(connection);
        }

        if (found <= (supportedVersion ?? SchemaMigrations.LatestVersion)) return false;

        DatabaseBackup.RestoreFrom(snapshot, databasePath);
        return true;
    }

    public static void Delete(string databasePath)
    {
        // 写しを開くと -wal と -shm もできる
        foreach (var suffix in (string[])["", "-wal", "-shm"])
        {
            try
            {
                File.Delete(PathFor(databasePath) + suffix);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 次の起動でまた試す
            }
        }
    }
}
