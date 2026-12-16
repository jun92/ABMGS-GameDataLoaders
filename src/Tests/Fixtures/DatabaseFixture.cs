using Testcontainers.PostgreSql;
using Npgsql;

namespace Tests.Fixtures;

public class DatabaseFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _postgresContainer;
    public string ConnectionString;
    public async ValueTask InitializeAsync()
    {
        await InitializePostgresTestContainer();
    }
    public async ValueTask DisposeAsync()
    {
        if (_postgresContainer is not null)
        {
            await _postgresContainer.StopAsync();
        }
    }

    private async ValueTask InitializePostgresTestContainer()
    {
        _postgresContainer = new PostgreSqlBuilder(image: "postgres")
            .WithDatabase("GameDataTest")
            .WithUsername("tester")
            .WithPassword("testerpassword")
            .Build();
        
        await _postgresContainer.StartAsync();
        ConnectionString = _postgresContainer.GetConnectionString();
    }
}