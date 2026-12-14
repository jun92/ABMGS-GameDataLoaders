
using System.Data;
using System.Reflection.Metadata.Ecma335;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using JsonLoader.Enums;

namespace JsonLoader;

public sealed record SyncBatchResult(
    IReadOnlyList<string> UpdatedTables,
    IReadOnlyList<string> SkippedTables,
    long MaxVersion);


public sealed partial class PostgresTableLoader(
    NpgsqlDataSource dataSource,
    string schemaName = "game_data",
    RemovedColumnPolicy removedColumnPolicy = RemovedColumnPolicy.DropNotNull, 
    string syncStateTableName = "__sync_state",
    string? notifyChannel = "game_data_updated",
    bool allowSchemaChanges = true)
{
    private const string SystemPkColumn = "__row_id";
    private readonly string _schemaName = SanitizeIdentifier(schemaName);
    private readonly RemovedColumnPolicy _removedColumnPolicy = removedColumnPolicy;
    private readonly string _syncStateTableName = SanitizeIdentifier(syncStateTableName);
    private readonly string?  _notifyChannel = string.IsNullOrWhiteSpace(notifyChannel) ? null : SanitizeIdentifier(notifyChannel);
    private readonly bool _allowSchemaChanges = allowSchemaChanges;

    private sealed record ExistingColumnInfo(string DataType, bool IsNullable);
    private sealed record SyncStateInfo(long Version, string SchemaFingerprint, string ContentHash);

    public async Task<SyncBatchResult> SyncAllAsync(
        IReadOnlyList<TableSchemaInfo> tables, CancellationToken ct = default)
    {
        var updatedTables = new List<string>();
        var skippedTables = new List<string>();
        long maxVersion = 0;
        if (tables.Count == 0)
        {
            return new SyncBatchResult(updatedTables, skippedTables, maxVersion);
        }
        
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(ct);
        try
        {
            // Prevent concurrent loader executions on the same schema
            await AcquireSyncLockAsync(conn, tx, ct);

            await ExecuteNonQueryAsync(conn, tx, $"CREATE SCHEMA IF NOT EXISTS {Quote(_schemaName)};", ct);
            await EnsureSyncStateTableAsync(conn, tx, ct);


            var syncStates = await GetSyncStatesAsync(conn, tx, ct);
            foreach (var tableInfo in tables)
            {
                if (tableInfo.Columns.Count == 0) continue;
                var tableName = SanitizeIdentifier(tableInfo.TableName);
                if (string.Equals(tableName, _syncStateTableName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Forbidden table name({_syncStateTableName}) conflicts with sync state table.");
                }
                if(tableInfo.Columns.Keys.Any(k 
                       => string.Equals(SanitizeIdentifier(k), SystemPkColumn, StringComparison.InvariantCultureIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"Forbidden column name({SystemPkColumn}) used in table {tableName}");
                }

                var existingColumns = await GetExistingColumnsAsync(conn, tx, tableName, ct);
                if (existingColumns.Count > 0 &&
                    syncStates.TryGetValue(tableName, out var state) &&
                    string.Equals(state.ContentHash, tableInfo.ContentHash, StringComparison.Ordinal) &&
                    string.Equals(state.SchemaFingerprint, tableInfo.SchemaFingerprint,
                        StringComparison.Ordinal))
                {
                    skippedTables.Add(tableName);
                    maxVersion = Math.Max(maxVersion, state.Version);
                    continue;   
                }

                var columnList = tableInfo.Columns.Values.ToList();
                var rowCount = columnList[0].Values.Count;

                if (existingColumns.Count == 0)
                {
                    if (!_allowSchemaChanges)
                    {
                        throw new InvalidOperationException(
                            $"Schema changes are disabled(AllowSchemaChanges=false), but table '{tableName}' does not exist.");
                    }

                    await CreateTableAsync(conn, tx, tableName, columnList, ct);
                }
                else if (HasSchemaChanges(columnList, existingColumns))
                {
                    if (!_allowSchemaChanges)
                    {
                        throw new InvalidOperationException(
                            $"Schema changes are disabled (AllowSchemaChanges=false), but table '{tableName}' requires DDL changes.");
                    }

                    var truncateSql = $"TRUNCATE TABLE {Quote(_schemaName)}.{Quote(tableName)} RESTART IDENTITY";
                    await ExecuteNonQueryAsync(conn, tx, truncateSql, ct);
                    await SyncExistingTableSchemaAsync(conn, tx, tableName, columnList, existingColumns, ct);
                }
                else
                {
                    // Data-only update: DELETE avoids ACCESS EXCLUSIVE lock so backend SELECTs are never blocked
                    var deleteSql = $"DELETE FROM {Quote(_schemaName)}.{Quote(tableName)};";
                    await ExecuteNonQueryAsync(conn, tx, deleteSql, ct);
                }

                if (rowCount > 0)
                {
                    await BulkInsertAsync(conn, tableName, columnList, rowCount, ct);
                }

                var newVersion = await UpsertSyncStateAsync(
                    conn, tx, tableName, tableInfo.SchemaFingerprint, tableInfo.ContentHash, ct);
                maxVersion = Math.Max(maxVersion, newVersion);
                updatedTables.Add(tableName);
            }

            if (updatedTables.Count > 0 && _notifyChannel is not null)
            {
                var payload = JsonSerializer.Serialize(
                    new
                    {
                        schema = _schemaName,
                        maxVersion,
                        changedTables = updatedTables,
                        updatedAtUtc = DateTimeOffset.UtcNow
                    });
                await SendNotifyAsync(conn, tx, _notifyChannel, payload, ct);
            }
            await tx.CommitAsync(ct);
            return new SyncBatchResult(updatedTables, skippedTables, maxVersion);
        }
        catch (Exception e)
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private bool HasSchemaChanges(
        List<ColumnData> incomingColumns, 
        Dictionary<string, ExistingColumnInfo> existingColumns)
    {
        var incomingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in incomingColumns)
        {
            var colName = SanitizeIdentifier(col.Name);
            incomingNames.Add(colName);
            var targetType = MapToPgDataType(col.Type);

            if (!existingColumns.TryGetValue(colName, out var existing)) return true;
            if (!string.Equals(existing.DataType, targetType, StringComparison.OrdinalIgnoreCase)) return true;
            if (existing.IsNullable != col.IsNullable) return true;
        }

        foreach (var (colName, existing) in existingColumns)
        {
            if (string.Equals(colName, SystemPkColumn, StringComparison.OrdinalIgnoreCase)
                || incomingNames.Contains(colName))
                continue;
            if (_removedColumnPolicy == RemovedColumnPolicy.DropColumn || !existing.IsNullable)
                return true;
        }
        return false;
    }

    public async Task SyncAndLoadAsync(
        string rawTableName,
        Dictionary<string, ColumnData> columns,
        CancellationToken ct = default)
    {
        if (columns.Count == 0) return;
        var tableName = SanitizeIdentifier(rawTableName);
        if (columns.Keys.Any(k =>
                string.Equals(SanitizeIdentifier(k), SystemPkColumn, StringComparison.InvariantCultureIgnoreCase)))
        {
            throw new InvalidOperationException($"Forbidden column name({SystemPkColumn}) used in table {tableName}");
        }

        var columnList = columns.Values.ToList();
        var rowCount = columnList[0].Values.Count;
        
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(ct);
        try
        {
            await ExecuteNonQueryAsync(conn, tx, $"CREATE SCHEMA IF NOT EXISTS {Quote(_schemaName)};", ct);
            Dictionary<string, ExistingColumnInfo> existingColumns = await GetExistingColumnsAsync(conn, tx, tableName, ct);
            if (existingColumns.Count == 0)
            {
                await CreateTableAsync(conn, tx, tableName, columnList, ct);
            }
            else
            {
                var dropSql = $"TRUNCATE TABLE {Quote(_schemaName)}.{Quote(tableName)} RESTART IDENTITY";
                await ExecuteNonQueryAsync(conn, tx, dropSql, ct);
                await SyncExistingTableSchemaAsync(conn, tx, tableName, columnList, existingColumns, ct);
            }

            if (rowCount > 0)
            {
                await BulkInsertAsync(conn, tableName, columnList, rowCount, ct);
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private async Task AcquireSyncLockAsync(
        NpgsqlConnection conn, 
        NpgsqlTransaction tx,
        CancellationToken ct)
    {
        const string sql = "SELECT pg_advisory_xact_lock(hashtext(@lockkey));";
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("@lockkey", $"gamedata_sync:{_schemaName}");
        await cmd.ExecuteScalarAsync(ct);
    }

    private async Task EnsureSyncStateTableAsync(
        NpgsqlConnection conn, 
        NpgsqlTransaction tx,
        CancellationToken ct)
    {
        var sql = $"""
                   CREATE TABLE IF NOT EXISTS {Quote(_schemaName)}.{Quote(_syncStateTableName)} (
                       "table_name" text PRIMARY KEY,
                       "version" bigint NOT NULL,
                       "schema_fingerprint" text NOT NULL,
                       "content_hash" text NOT NULL,
                       "updated_at" timestampz NOT NULL DEFAULT now()
                   );
                   """;
        await ExecuteNonQueryAsync(conn, tx, sql, ct);
    }

    private async Task<Dictionary<string, SyncStateInfo>> GetSyncStatesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        CancellationToken ct)
    {
        var sql = $"""
                   SELECT "table_name", "version", "schema_fingerprint", "content_hash" 
                   FROM {Quote(_schemaName)}.{Quote(_syncStateTableName)};
                   """;
        var result = new Dictionary<string, SyncStateInfo>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result[reader.GetString(0)] = new SyncStateInfo(
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3)
                );
        }
        return result;
    }

    private async Task<long> UpsertSyncStateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string tableName,
        string schemaFingerprint,
        string contentHash,
        CancellationToken ct)
    {
        var fullTable = $"{Quote(_schemaName)}.{Quote(_syncStateTableName)}";
        var sql = $"""
                   INSERT INTO {fullTable} ("table_name", "version", "schema_fingerprint", "content_hash", "updated_at")
                   VALUES (@tableName, 1, @schemaFp, @contentHash, now())
                   ON CONFLICT ("table_name") 
                   DO UPDATE SET
                       "version" = {fullTable}."version" + 1,
                       "schema_fingerprint" = EXCLUDED."schema_fingerprint",
                       "updated_at" = now()
                   RETURNING "version";
                   """;
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("@tableName", tableName);
        cmd.Parameters.AddWithValue("@schemaFingerprint", schemaFingerprint);
        cmd.Parameters.AddWithValue("@contentHash", contentHash);
        var result = await cmd.ExecuteNonQueryAsync(ct);
        return Convert.ToInt64(result);
    }

    private static async Task SendNotifyAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx, 
        string channel,
        string payload, 
        CancellationToken ct)
    {
        const string sql = "SELECT pg_notify(@channel, @payload);";
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("@channel", channel);
        cmd.Parameters.AddWithValue("@payload", payload);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task BulkInsertAsync(
        NpgsqlConnection conn,
        string tableName,
        List<ColumnData> columns, 
        int rowCount,
        CancellationToken ct = default)
    {
        var colNames = string.Join(", ", columns.Select(c => Quote(SanitizeIdentifier(c.Name))));
        var copySql = $"COPY {Quote(_schemaName)}.{Quote(tableName)} ({colNames}) FROM STDIN (FORMAT BINARY)";
        await using var writer = await conn.BeginBinaryImportAsync(copySql, ct);
        for (int rowIdx = 0; rowIdx < rowCount; rowIdx++)
        {
            await writer.StartRowAsync(ct);
            foreach (var col in columns)
            {
                var value = col.Values[rowIdx];
                if(value is null) await writer.WriteNullAsync(ct);
                else await writer.WriteAsync(value, MapToNpgsqlDbType(col.Type), ct);
            }
        }
        await writer.CompleteAsync(ct);
    }

    private async Task SyncExistingTableSchemaAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string tableName,
        List<ColumnData> incomingColumns,
        Dictionary<string, ExistingColumnInfo> existingColumns,
        CancellationToken ct = default)
    {
        var fullTableName = $"{Quote(_schemaName)}.{Quote(tableName)}";
        var incomingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var col in incomingColumns)
        {
            var colName = SanitizeIdentifier(col.Name);
            incomingNames.Add(colName);
            var targetPgType = MapToPgDataType(col.Type);
            if (!existingColumns.TryGetValue(colName, out var existing))
            {
                var nullability = col.IsNullable ? "NULL" : "NOT NULL";
                var addSql = $"ALTER TABLE {fullTableName} ADD COLUMN {Quote(colName)} {targetPgType} {nullability};";
                await ExecuteNonQueryAsync(conn, tx, addSql, ct);
                continue;
            }

            if (!string.Equals(existing.DataType, targetPgType, StringComparison.OrdinalIgnoreCase))
            {
                var alterTypeSql =
                    $"ALTER TABLE {fullTableName} ALTER COLUMN {Quote(colName)} TYPE {targetPgType} USING NULL::{targetPgType};";
                await ExecuteNonQueryAsync(conn, tx, alterTypeSql, ct);
            }

            if (existing.IsNullable != col.IsNullable)
            {
                var nullAction = col.IsNullable ? "DROP NOT NULL" : "SET NOT NULL";
                var alterNullSql = $"ALTER TABLE {fullTableName} ALTER COLUMN {Quote(colName)} {nullAction};";
                await ExecuteNonQueryAsync(conn, tx, alterNullSql, ct);
            }
        }

        foreach (var (colName, existing) in existingColumns)
        {
            if (string.Equals(colName, SystemPkColumn, StringComparison.OrdinalIgnoreCase) || incomingNames.Contains(colName))
            {
                continue;
            }

            if (_removedColumnPolicy == RemovedColumnPolicy.DropColumn)
            {
                await ExecuteNonQueryAsync(conn, tx, $"ALTER TABLE {fullTableName} DROP COLUMN {Quote(colName)};", ct);
            }
            else
            {
                await ExecuteNonQueryAsync(conn, tx, $"ALTER TABLE {fullTableName} ALTER COLUMN {Quote(colName)} DROP NOT NULL;", ct);
            }
        }
    }

    private async Task CreateTableAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string tableName,
        List<ColumnData> columns,
        CancellationToken ct = default)
    {
        var pkDef = $"{Quote(SystemPkColumn)} bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY";
        var colDefs = columns.Select(col =>
        {
            var colName = Quote(SanitizeIdentifier(col.Name));
            var pgType = MapToPgDataType(col.Type);
            var nullability = col.IsNullable ? "NULL" : "NOT NULL";
            return $"{colName} {pgType} {nullability}";
        });
        var allDefs = new[] {pkDef}.Concat(colDefs);
        var sql = $"CREATE TABLE {Quote(_schemaName)}.{Quote(tableName)} ({string.Join(", ", allDefs)});";
        await ExecuteNonQueryAsync(conn, tx, sql, ct);
    }

    private static string MapToPgDataType(ColumnType type) => type switch
    {
        ColumnType.Boolean => "boolean",
        ColumnType.Integer => "bigint",
        ColumnType.Float => "real",
        ColumnType.Double => "double precision",
        ColumnType.Json => "jsonb",
        _ => "text"
    };

    private static NpgsqlDbType MapToNpgsqlDbType(ColumnType type) => type switch
    {
        ColumnType.Boolean => NpgsqlDbType.Boolean,
        ColumnType.Integer => NpgsqlDbType.Bigint,
        ColumnType.Float => NpgsqlDbType.Real,
        ColumnType.Double => NpgsqlDbType.Double,
        ColumnType.Json => NpgsqlDbType.Jsonb,
        _ => NpgsqlDbType.Text
    };

    private async Task<Dictionary<string, ExistingColumnInfo>> GetExistingColumnsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string tableName,
        CancellationToken ct = default)
    {
        const string sql = "SELECT column_name, data_type, is_nullable FROM information_schema.columns WHERE table_schema = @schema AND table_name = @table";
        var result = new Dictionary<string, ExistingColumnInfo>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("@schema", _schemaName);
        cmd.Parameters.AddWithValue("@table", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var colName = reader.GetString(0);
            var dataType = reader.GetString(1);
            var isNullable = string.Equals(reader.GetString(2), "YES", StringComparison.OrdinalIgnoreCase);
            result[colName] = new ExistingColumnInfo(dataType, isNullable);
        }
        return result;
    }

    private static async Task ExecuteNonQueryAsync(
        NpgsqlConnection conn, 
        NpgsqlTransaction tx,
        string sql, 
        CancellationToken ct = default)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string SanitizeIdentifier(string raw)
    {
        var cleaned = InvalidIndetifierRegex().Replace(raw.Trim().ToLowerInvariant(), "_");
        if(string.IsNullOrEmpty(cleaned) || char.IsDigit(cleaned[0]))
            cleaned = "_" + cleaned;
        return cleaned;
    }

    private static string Quote(string identifier) => $"\"{identifier}\"";

    [GeneratedRegex(@"[^a-z0-9_]")]
    private static partial Regex InvalidIndetifierRegex();

}