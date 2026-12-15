namespace Tests.Fixtures;

[CollectionDefinition(nameof(Name))]
public class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
    public const string Name = "PostgresDatabaseFixture";
}