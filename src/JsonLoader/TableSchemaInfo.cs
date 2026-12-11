using JsonLoader.Enums;

namespace JsonLoader;

public sealed class TableSchemaConfig
{
    public string? PrimaryKey { get; set; }
    public Dictionary<string, string>? Columns { get; set; }
}

public class TableSchemaInfo
{
    public required string TableName { get; init; }
    public required string PrimaryKeyColumn { get; init; }
    public required Dictionary<string, ColumnData> Columns { get; init; }
    public required string SchemaFingerprint  { get; init; }
    public required string ContentHash  { get; init; }
}