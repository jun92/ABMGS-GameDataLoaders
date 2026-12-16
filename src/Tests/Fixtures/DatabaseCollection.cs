namespace Tests.Fixtures;

[CollectionDefinition(Name)]
public class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
    public const string Name = "PostgresDatabaseFixture";
}