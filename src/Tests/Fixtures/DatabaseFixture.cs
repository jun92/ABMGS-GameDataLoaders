using Microsoft.Extensions.Configuration;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Tests.Fixtures;

public class DatabaseFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _postgresContainer;
    public string ConnectionString { get; private set; } = string.Empty;
    public NpgsqlDataSource DataSource { get; private set; } = null!;
    public bool IsUsingDockerFallback { get; private set; }

    public async ValueTask InitializeAsync()
    {
        var config = new ConfigurationBuilder()
            .AddUserSecrets<DatabaseFixture>(optional: true)
            .AddEnvironmentVariables()
            .Build();

        var rawConnectionString = config.GetConnectionString("PostgresTest");
        if (!string.IsNullOrWhiteSpace(rawConnectionString))
        {
            var targetBuilder = new NpgsqlConnectionStringBuilder(rawConnectionString);
            if (string.IsNullOrWhiteSpace(targetBuilder.Database))
            {
                throw new InvalidOperationException(
                    "Target database name must be specified in 'PostgresTest' connection string.");
            }

            await EnsureDatabaseExistsAsync(targetBuilder);
            ConnectionString = targetBuilder.ConnectionString;
        }
        else
        {
            IsUsingDockerFallback = true;
            _postgresContainer = new PostgreSqlBuilder(image: "postgres")
                .WithDatabase("game_data_test")
                .WithUsername("tester")
                .WithPassword("testerpassword")
                .Build();

            await _postgresContainer.StartAsync();
            ConnectionString = _postgresContainer.GetConnectionString();
        }

        DataSource = NpgsqlDataSource.Create(ConnectionString);
    }

    /// <summary>
    /// Resets the target schema only before a test starts, leaving generated tables intact after completion for inspection.
    /// </summary>
    public async Task<string> PrepareSchemaAsync(string schemaName, CancellationToken ct = default)
    {
        await using var conn = await DataSource.OpenConnectionAsync(ct);
        var quotedSchema = "\"" + schemaName.Replace("\"", "\"\"") + "\"";
        await using var cmd = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {quotedSchema} CASCADE;", conn);
        await cmd.ExecuteNonQueryAsync(ct);
        return schemaName;
    }

    public async ValueTask DisposeAsync()
    {
        if (DataSource is not null)
        {
            await DataSource.DisposeAsync();
        }

        if (_postgresContainer is not null)
        {
            await _postgresContainer.DisposeAsync();
        }
    }

    private static async Task EnsureDatabaseExistsAsync(NpgsqlConnectionStringBuilder targetBuilder)
    {
        var targetDbName = targetBuilder.Database!;
        var adminBuilder = new NpgsqlConnectionStringBuilder(targetBuilder.ConnectionString)
        {
            Database = "postgres",
            Pooling = false
        };

        await using var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString);
        await adminConn.OpenAsync();

        await using var checkCmd = new NpgsqlCommand(
            "SELECT 1 FROM pg_database WHERE datname = @dbName;",
            adminConn);
        checkCmd.Parameters.AddWithValue("@dbName", targetDbName);
        var exists = await checkCmd.ExecuteScalarAsync() is not null;

        if (!exists)
        {
            var quotedDb = "\"" + targetDbName.Replace("\"", "\"\"") + "\"";
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE {quotedDb};", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }
    }
}
