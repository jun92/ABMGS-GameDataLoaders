using System.Text.Json;
using System.Text.Json.Nodes;
using JsonLoader;
using JsonLoader.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tests.Fixtures;

namespace Tests;

[Collection(DatabaseCollection.Name)]
public class TestsMain
{
    private readonly DatabaseFixture _db;

    public TestsMain(DatabaseFixture db)
    {
        _db = db;
    }

    [Fact]
    public async Task Sync_ProvidedDataSourcesJson_MatchesExpectedSchemaAndRowData()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataSourceDir = FindRepoDataSourcesJsonPath();
        var schemaName = await _db.PrepareSchemaAsync("test_actual", ct);

        await using var sp = CreateServiceProvider(opts =>
        {
            opts.DataSourcePath = dataSourceDir;
            opts.CodeOutputPath = null;
            opts.SchemaName = schemaName;
        });

        var runner = sp.GetRequiredService<JsonDataLoaderRunner>();

        // 1. First run: create level_exp and rpg_items tables and load data
        var firstResult = await runner.RunAsync(ct);
        Assert.NotNull(firstResult);
        Assert.Equal(["level_exp", "rpg_items"], firstResult.UpdatedTables.OrderBy(x => x).ToArray());
        Assert.Empty(firstResult.SkippedTables);
        Assert.Equal(1, firstResult.MaxVersion);

        await using var conn = await _db.DataSource.OpenConnectionAsync(ct);

        // 2. Verify DB schema and row data match every JSON file in DataSources/Json
        foreach (var jsonFile in Directory.GetFiles(dataSourceDir, "*.json").OrderBy(f => f))
        {
            var parsed = JsonTableParser.ParseFile(jsonFile);
            var tableName = parsed.TableName.ToLowerInvariant();

            var dbColumns = await GetDbColumnsAsync(conn, schemaName, tableName, ct);

            // Verify system PK (__row_id) and all JSON columns have the expected types and nullability
            Assert.True(dbColumns.TryGetValue("__row_id", out var pkCol));
            Assert.Equal("bigint", pkCol.DataType);
            Assert.False(pkCol.IsNullable);
            Assert.Equal(parsed.Columns.Count + 1, dbColumns.Count);

            foreach (var col in parsed.Columns.Values)
            {
                var colKey = col.Name.ToLowerInvariant();
                Assert.True(dbColumns.TryGetValue(colKey, out var actualCol), $"Missing column '{colKey}' in '{tableName}'");
                Assert.Equal(ExpectedPgType(col.Type), actualCol.DataType);
                Assert.Equal(col.IsNullable, actualCol.IsNullable);
            }

            // Compare every row in the raw JSON array 1:1 against the rows stored in the database
            await AssertTableRowsMatchRawJsonAsync(conn, schemaName, tableName, parsed, jsonFile, ct);
        }

        // 3. Second run without changes: verify both tables are skipped
        var secondResult = await runner.RunAsync(ct);
        Assert.NotNull(secondResult);
        Assert.Empty(secondResult.UpdatedTables);
        Assert.Equal(["level_exp", "rpg_items"], secondResult.SkippedTables.OrderBy(x => x).ToArray());
        Assert.Equal(1, secondResult.MaxVersion);
    }

    [Fact]
    public async Task Sync_WhenJsonSchemaAndDataChange_AppliesMigrationOnRerun()
    {
        var ct = TestContext.Current.CancellationToken;
        var schemaName = await _db.PrepareSchemaAsync("test_evolve", ct);
        using var tempDir = new TempJsonDirectory();

        tempDir.WriteSchema("items.json", """{ "primaryKey": "id" }""");
        tempDir.WriteData("items.json", """
            [
              { "id": 1, "name": "목검", "price": 100, "legacy_tag": "starter" },
              { "id": 2, "name": "철검", "price": 300, "legacy_tag": "basic" }
            ]
            """);

        await using var sp = CreateServiceProvider(opts =>
        {
            opts.DataSourcePath = tempDir.RootPath;
            opts.CodeOutputPath = null;
            opts.SchemaName = schemaName;
            opts.RemovedColumnPolicy = RemovedColumnPolicy.DropNotNull;
        });
        var runner = sp.GetRequiredService<JsonDataLoaderRunner>();

        // First run (v1 schema)
        var v1Result = await runner.RunAsync(ct);
        Assert.NotNull(v1Result);
        Assert.Equal(1, v1Result.MaxVersion);

        // Update to v2 JSON:
        // - Remove legacy_tag column (with DropNotNull policy, column remains and becomes nullable)
        // - Change price type (integer -> float: bigint -> double precision)
        // - Add new columns: grade (text) and meta (jsonb)
        // - Update existing rows and insert a 3rd row
        tempDir.WriteData("items.json", """
            [
              { "id": 1, "name": "수련용 목검", "price": 120.5, "grade": "Common", "meta": { "tier": 1 } },
              { "id": 2, "name": "강철 장검", "price": 350.75, "grade": "Rare", "meta": { "tier": 2 } },
              { "id": 3, "name": "미스릴 검", "price": 999.0, "grade": "Epic", "meta": { "tier": 3 } }
            ]
            """);

        // Second run (v2 schema migration + data refresh)
        var v2Result = await runner.RunAsync(ct);
        Assert.NotNull(v2Result);
        Assert.Equal(["items"], v2Result.UpdatedTables);
        Assert.Equal(2, v2Result.MaxVersion);

        await using var conn = await _db.DataSource.OpenConnectionAsync(ct);
        var cols = await GetDbColumnsAsync(conn, schemaName, "items", ct);

        Assert.Equal("double precision", cols["price"].DataType);
        Assert.Equal("text", cols["grade"].DataType);
        Assert.False(cols["grade"].IsNullable);
        Assert.Equal("jsonb", cols["meta"].DataType);
        Assert.True(cols.ContainsKey("legacy_tag"));
        Assert.True(cols["legacy_tag"].IsNullable); // Verify DropNotNull policy applied

        await using var cmd = new NpgsqlCommand(
            $"""SELECT id, name, price, grade, legacy_tag, meta FROM "{schemaName}"."items" ORDER BY id;""",
            conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var rows = new List<(long Id, string Name, double Price, string Grade, bool LegacyIsNull, string Meta)>();
        while (await reader.ReadAsync(ct))
        {
            rows.Add((
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetDouble(2),
                reader.GetString(3),
                reader.IsDBNull(4),
                reader.GetString(5)));
        }

        Assert.Equal(3, rows.Count);
        Assert.Equal("수련용 목검", rows[0].Name);
        Assert.Equal(120.5, rows[0].Price, precision: 5);
        Assert.Equal("Common", rows[0].Grade);
        Assert.True(rows[0].LegacyIsNull);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"tier":1}"""), JsonNode.Parse(rows[0].Meta)));
        Assert.Equal(3, rows[2].Id);
    }

    [Fact]
    public async Task Sync_WhenColumnRemovedWithDropColumnPolicy_DropsColumnOnRerun()
    {
        var ct = TestContext.Current.CancellationToken;
        var schemaName = await _db.PrepareSchemaAsync("test_dropcol", ct);
        using var tempDir = new TempJsonDirectory();

        tempDir.WriteSchema("monsters.json", """{ "primaryKey": "monster_id" }""");
        tempDir.WriteData("monsters.json", """
            [
              { "monster_id": 101, "name": "슬라임", "obsolete_field": "remove_me" }
            ]
            """);

        await using var sp = CreateServiceProvider(opts =>
        {
            opts.DataSourcePath = tempDir.RootPath;
            opts.CodeOutputPath = null;
            opts.SchemaName = schemaName;
            opts.RemovedColumnPolicy = RemovedColumnPolicy.DropColumn;
        });
        var runner = sp.GetRequiredService<JsonDataLoaderRunner>();

        await runner.RunAsync(ct);

        // Remove obsolete_field and re-run
        tempDir.WriteData("monsters.json", """
            [
              { "monster_id": 101, "name": "킹슬라임" }
            ]
            """);

        var rerunResult = await runner.RunAsync(ct);
        Assert.NotNull(rerunResult);
        Assert.Equal(2, rerunResult.MaxVersion);

        await using var conn = await _db.DataSource.OpenConnectionAsync(ct);
        var cols = await GetDbColumnsAsync(conn, schemaName, "monsters", ct);

        Assert.False(cols.ContainsKey("obsolete_field"));
        Assert.True(cols.ContainsKey("monster_id"));
        Assert.True(cols.ContainsKey("name"));
    }

    [Fact]
    public async Task Sync_WhenAllowSchemaChangesIsFalse_ThrowsAndRollsBackSchemaChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var schemaName = await _db.PrepareSchemaAsync("test_locked", ct);
        using var tempDir = new TempJsonDirectory();

        tempDir.WriteSchema("quests.json", """{ "primaryKey": "quest_id" }""");
        tempDir.WriteData("quests.json", """
            [
              { "quest_id": 1, "title": "첫 모험" }
            ]
            """);

        // Allow schema creation on initial load
        await using (var initSp = CreateServiceProvider(opts =>
        {
            opts.DataSourcePath = tempDir.RootPath;
            opts.CodeOutputPath = null;
            opts.SchemaName = schemaName;
            opts.AllowSchemaChanges = true;
        }))
        {
            await initSp.GetRequiredService<JsonDataLoaderRunner>().RunAsync(ct);
        }

        // Add new column reward_gold and re-run with AllowSchemaChanges = false
        tempDir.WriteData("quests.json", """
            [
              { "quest_id": 1, "title": "첫 모험(수정)", "reward_gold": 500 }
            ]
            """);

        await using var lockedSp = CreateServiceProvider(opts =>
        {
            opts.DataSourcePath = tempDir.RootPath;
            opts.CodeOutputPath = null;
            opts.SchemaName = schemaName;
            opts.AllowSchemaChanges = false;
        });
        var lockedRunner = lockedSp.GetRequiredService<JsonDataLoaderRunner>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => lockedRunner.RunAsync(ct));

        // Verify transaction rollback preserved the existing v1 schema and data
        await using var conn = await _db.DataSource.OpenConnectionAsync(ct);
        var cols = await GetDbColumnsAsync(conn, schemaName, "quests", ct);
        Assert.False(cols.ContainsKey("reward_gold"));

        await using var cmd = new NpgsqlCommand(
            $"""SELECT title FROM "{schemaName}"."quests" WHERE quest_id = 1;""", conn);
        var title = (string?)await cmd.ExecuteScalarAsync(ct);
        Assert.Equal("첫 모험", title);
    }

    private ServiceProvider CreateServiceProvider(Action<LoaderOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.Configure(configure);
        services.AddSingleton(_db.DataSource);
        services.AddTransient<JsonDataLoaderRunner>();
        return services.BuildServiceProvider();
    }

    private static string FindRepoDataSourcesJsonPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "DataSources", "Json");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate 'DataSources/Json' from test base directory.");
    }

    private static string ExpectedPgType(ColumnType type) => type switch
    {
        ColumnType.Boolean => "boolean",
        ColumnType.Integer => "bigint",
        ColumnType.Float => "real",
        ColumnType.Double => "double precision",
        ColumnType.Json => "jsonb",
        _ => "text"
    };

    private sealed record DbColumnMeta(string DataType, bool IsNullable);

    private static async Task<Dictionary<string, DbColumnMeta>> GetDbColumnsAsync(
        NpgsqlConnection conn,
        string schemaName,
        string tableName,
        CancellationToken ct)
    {
        const string sql = """
            SELECT column_name, data_type, is_nullable
            FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = @table;
            """;
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@schema", schemaName);
        cmd.Parameters.AddWithValue("@table", tableName);

        var dict = new Dictionary<string, DbColumnMeta>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            dict[reader.GetString(0)] = new DbColumnMeta(
                reader.GetString(1),
                string.Equals(reader.GetString(2), "YES", StringComparison.OrdinalIgnoreCase));
        }
        return dict;
    }

    private static async Task AssertTableRowsMatchRawJsonAsync(
        NpgsqlConnection conn,
        string schemaName,
        string tableName,
        TableSchemaInfo parsed,
        string jsonFilePath,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(jsonFilePath, ct));
        var jsonRows = doc.RootElement.EnumerateArray().ToArray();

        var orderedCols = parsed.Columns.Values.ToList();
        var selectCols = string.Join(", ", orderedCols.Select(c => $"\"{c.Name.ToLowerInvariant()}\""));
        var pkColName = parsed.PrimaryKeyColumn.ToLowerInvariant();
        var sql = $"""SELECT {selectCols} FROM "{schemaName}"."{tableName}" ORDER BY "__row_id";""";

        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        int rowIndex = 0;
        while (await reader.ReadAsync(ct))
        {
            Assert.True(rowIndex < jsonRows.Length, $"DB has more rows than JSON in '{tableName}' (PK: {pkColName}).");
            var expectedObj = jsonRows[rowIndex];

            for (int colIdx = 0; colIdx < orderedCols.Count; colIdx++)
            {
                var col = orderedCols[colIdx];
                var hasProp = expectedObj.TryGetProperty(col.Name, out var prop)
                              && prop.ValueKind != JsonValueKind.Null;

                if (!hasProp)
                {
                    Assert.True(reader.IsDBNull(colIdx), $"Expected NULL at row {rowIndex}, col '{col.Name}'");
                    continue;
                }

                switch (col.Type)
                {
                    case ColumnType.Boolean:
                        Assert.Equal(prop.GetBoolean(), reader.GetBoolean(colIdx));
                        break;
                    case ColumnType.Integer:
                        Assert.Equal(prop.GetInt64(), reader.GetInt64(colIdx));
                        break;
                    case ColumnType.Double:
                        Assert.Equal(prop.GetDouble(), reader.GetDouble(colIdx), precision: 6);
                        break;
                    case ColumnType.Json:
                        Assert.True(
                            JsonNode.DeepEquals(JsonNode.Parse(prop.GetRawText()), JsonNode.Parse(reader.GetString(colIdx))),
                            $"JSON mismatch at row {rowIndex}, col '{col.Name}'");
                        break;
                    default:
                        Assert.Equal(prop.ToString(), reader.GetString(colIdx));
                        break;
                }
            }
            rowIndex++;
        }

        Assert.Equal(jsonRows.Length, rowIndex);
    }

    private sealed class TempJsonDirectory : IDisposable
    {
        public string RootPath { get; } = Path.Combine(Path.GetTempPath(), $"jsonloader_tests_{Guid.NewGuid():N}");
        private string SchemasPath => Path.Combine(RootPath, "Schemas");

        public TempJsonDirectory()
        {
            Directory.CreateDirectory(SchemasPath);
        }

        public void WriteSchema(string fileName, string content)
            => File.WriteAllText(Path.Combine(SchemasPath, fileName), content);

        public void WriteData(string fileName, string content)
            => File.WriteAllText(Path.Combine(RootPath, fileName), content);

        public void Dispose()
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
    }
}
