using JsonLoader.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace JsonLoader;

public sealed class JsonDataLoaderWorker(
    IOptions<LoaderOptions> options,
    IHostApplicationLifetime appLifetime,
    ILogger<JsonDataLoaderWorker> logger,
    NpgsqlDataSource? dataSource = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var opts = options.Value;
            var sourceDir = Path.GetFullPath(opts.DataSourcePath);
            var schemaDir = !string.IsNullOrWhiteSpace(opts.SchemaPath) ? Path.GetFullPath(opts.SchemaPath) : null;
            var codeOutputDir = !string.IsNullOrWhiteSpace(opts.CodeOutputPath) ? Path.GetFullPath(opts.CodeOutputPath) : null;
            
            logger.LogInformation("Starting JSON Data Loader. DataSourcePath: {SourceDir}, CodeOnly: {CodeOnly}",
                sourceDir, opts.CodeOnly);

            if (opts.CodeOnly && codeOutputDir is null)
            {
                throw new InvalidOperationException("CodeOutputPath must be specified when CodeOnly is true.");
            }

            if (!Directory.Exists(sourceDir))
            {
                logger.LogWarning("Data source directory does not exist: {SourceDir}", sourceDir);
                return;
            }

            if (codeOutputDir is not null)
            {
                Directory.CreateDirectory(codeOutputDir);
            }

            var jsonFiles = Directory.GetFiles(sourceDir, "*.json", SearchOption.TopDirectoryOnly);
            logger.LogInformation("Found {Count} JSON file(s) to process.", jsonFiles.Length);

            PostgresTableLoader? loader = null;
            if (!opts.CodeOnly)
            {
                if (dataSource is null)
                {
                    throw new InvalidOperationException("NpgsqlDataSource is required when CodeOnly is false.");
                }
                loader = new PostgresTableLoader(dataSource, "game_data", RemovedColumnPolicy.DropNotNull);
            }
            var tableMetadatas = new List<TableCodeMetadata>();
            
            foreach (var filePath in jsonFiles)
            {
                stoppingToken.ThrowIfCancellationRequested();

                var tableName = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
                logger.LogInformation("Processing file '{FileName}' -> target table '{TableName}'",
                    Path.GetFileName(filePath), tableName);
                
                var schemaInfo = JsonTableParser.ParseFile(filePath, schemaDir);
                if (loader is not null)
                {
                    await loader.SyncAndLoadAsync(tableName, schemaInfo.Columns, stoppingToken);
                }
                if(codeOutputDir is not null)
                {
                    var metadata = CSharpRecordGenerator.BuildTableMetadata(schemaInfo);
                    tableMetadatas.Add(metadata);
                    var entityCode = CSharpRecordGenerator.GenerateEntityFileContent(
                        metadata,
                        opts.CodeNamespace);
                    var entityFilePath = Path.Combine(codeOutputDir, $"{metadata.ClassName}.g.cs");
                    await File.WriteAllTextAsync(entityFilePath, entityCode, stoppingToken);
                    logger.LogInformation("Generated C# record: {FilePath} (PK: {PrimaryKey})",entityFilePath, metadata.KeyColumnName);
                }
            }

            if (codeOutputDir is not null && tableMetadatas.Count > 0)
            {
                var contextCode = CSharpRecordGenerator.GenerateContextFileContent(
                    tableMetadatas,
                    opts.CodeNamespace,
                    opts.ContextClassName);
                var contextFilePath = Path.Combine(codeOutputDir, $"{opts.ContextClassName}.g.cs");
                await File.WriteAllTextAsync(contextFilePath, contextCode, stoppingToken);
                logger.LogInformation("Generated GameDataContext: {FilePath}", contextFilePath);
            }

            logger.LogInformation("JSON Data Loader completed successfully.");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("JSON Data Loader was cancelled.");
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "An unhandled error occurred while loading JSON data.");
            Environment.ExitCode = 1;
        }
        finally
        {
            appLifetime.StopApplication();
        }
    }
}