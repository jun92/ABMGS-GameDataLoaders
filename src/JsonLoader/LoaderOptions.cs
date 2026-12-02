namespace JsonLoader;

public sealed class LoaderOptions
{
    public const string SectionName = "LoaderOptions";
    public string DataSourcePath { get; set; } = "../../DataSources/Json";
    public string? SchemaPath { get; set; }
    public bool CodeOnly { get; set; } = false;
    public string? CodeOutputPath { get; set; } = "../../Generated";
    public string CodeNamespace { get; set; } = "SyncnetPlatform.GameData.Entities";
    public string ContextClassName { get; set; } = "AppGameDataContext";
}