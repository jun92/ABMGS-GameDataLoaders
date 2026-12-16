using Npgsql;
using Xunit;
using Tests.Fixtures;

namespace Tests;

[Collection(<DatabaseCollection.Name)]
public class TestsMain
{
    private readonly DatabaseFixture _db;

    public TestsMain(DatabaseFixture db)
    {
        _db = db;
    }
    [Fact]
    public async Task Test1()
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        
        Assert.True(true);
    }
}