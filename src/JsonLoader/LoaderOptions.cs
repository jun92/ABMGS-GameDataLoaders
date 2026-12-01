namespace JsonLoader;

public sealed class LoaderOptions
{
    public const string SectionName = "LoaderOptions";
    public string DataSourcePath { get; set; } = "../../DataSources/Json";
    public string? SchemaPath { get; set; }
    public string? CodeOutputPath { get; set; } = "../../Generated";
    public string CodeNameSpace { get; set; } = "SyncnetPlatform.GameData.Entities";
    public string ContextClassName { get; set; } = "AppGameDataContext";
}