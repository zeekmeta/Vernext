using Microsoft.Data.Sqlite;

namespace Vernext.Server;

/// <summary>
/// 从 schema 4 的版本、渠道发布和归档重建查询索引。
/// </summary>
internal sealed partial class CatalogStore
{
    /// <summary>
    /// 在初始化事务中完整替换两张派生表的内容，版本非法或优先级冲突时由调用方回滚并拒绝启动。
    /// </summary>
    private static void RebuildIndexes(SqliteConnection connection)
    {
        using (var schema = Command(connection, """
            CREATE TABLE IF NOT EXISTS release_keys (
                release_id TEXT PRIMARY KEY REFERENCES releases(release_id) ON DELETE CASCADE,
                app_id TEXT NOT NULL,
                version_key TEXT NOT NULL,
                UNIQUE (app_id, version_key)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS live_publications (
                release_id TEXT NOT NULL REFERENCES releases(release_id) ON DELETE CASCADE,
                app_id TEXT NOT NULL,
                channel TEXT NOT NULL,
                rid TEXT NOT NULL,
                version_key TEXT NOT NULL,
                is_forced INTEGER NOT NULL CHECK (is_forced IN (0, 1)),
                PRIMARY KEY (release_id, channel, rid)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS live_latest ON live_publications(app_id, channel, rid, version_key);
            CREATE INDEX IF NOT EXISTS live_forced ON live_publications(app_id, channel, rid, version_key) WHERE is_forced = 1;
            DELETE FROM live_publications;
            DELETE FROM release_keys;
            """))
            schema.ExecuteNonQuery();

        RebuildReleaseKeys(connection);
        using var publications = Command(connection, """
            INSERT INTO live_publications (release_id, app_id, channel, rid, version_key, is_forced)
            SELECT r.release_id, r.app_id, p.channel, a.rid, k.version_key, p.is_forced
            FROM releases r
            JOIN release_keys k ON k.release_id = r.release_id
            JOIN publications p ON p.release_id = r.release_id AND p.active = 1
            JOIN artifacts a ON a.release_id = r.release_id;
            """);
        publications.ExecuteNonQuery();
    }

    /// <summary>
    /// 流式读取所有版本，每个版本只编码一次。同一应用的等价版本由唯一索引拒绝。
    /// </summary>
    private static void RebuildReleaseKeys(SqliteConnection connection)
    {
        using var insert = Command(connection, """
            INSERT INTO release_keys (release_id, app_id, version_key) VALUES ($id, $app, $key);
            """);
        var id = insert.Parameters.Add("$id", SqliteType.Text);
        var app = insert.Parameters.Add("$app", SqliteType.Text);
        var key = insert.Parameters.Add("$key", SqliteType.Text);
        using var releases = Command(connection, "SELECT release_id, app_id, version FROM releases;");
        using var reader = releases.ExecuteReader();
        while (reader.Read())
        {
            id.Value = reader.GetString(0);
            app.Value = reader.GetString(1);
            key.Value = VersionOrderKey.Encode(reader.GetString(2));
            try { insert.ExecuteNonQuery(); }
            catch (SqliteException error) when (error.SqliteExtendedErrorCode == SQLitePCL.raw.SQLITE_CONSTRAINT_UNIQUE)
            {
                throw new InvalidDataException($"Duplicate version priority: appId={app.Value}, releaseId={id.Value}.", error);
            }
        }
    }
}
