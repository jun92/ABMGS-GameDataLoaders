using JsonLoader.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace JsonLoader;

public sealed partial class JsonDataLoaderWorker(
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
            
            LogStartingJsonDataLoader(sourceDir, opts.CodeOnly);

            if (opts.CodeOnly && codeOutputDir is null)
            {
                throw new InvalidOperationException("CodeOutputPath must be specified when CodeOnly is true.");
            }

            if (!Directory.Exists(sourceDir))
            {
                LogDataSourceDirectoryDoesNotExistSourcedir(sourceDir);
                return;
            }

            if (codeOutputDir is not null)
            {
                Directory.CreateDirectory(codeOutputDir);
            }


            var jsonFiles = Directory.GetFiles(sourceDir, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            
            LogFoundCountJsonFileSToProcess(jsonFiles.Length);
            
            // Phase 1: Parse and validate all JSON files before touching the DB
            var parsedTables = new List<TableSchemaInfo>(jsonFiles.Length);
            foreach (var filePath in jsonFiles)
            {
                stoppingToken.ThrowIfCancellationRequested();
                var tableName = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
                logger.LogInformation("Parsing file '{FileName}' -> target table '{Tablename}'", Path.GetFileName(filePath), tableName);
                var schemaInfo = JsonTableParser.ParseFile(filePath, schemaDir);
                parsedTables.Add(schemaInfo);
            }
            // Phase 2: Sync all tables atomically in a single transaction (+ __sync_state + pg_notify)
            if (!opts.CodeOnly)
            {
                if (dataSource is null)
                {
                    throw new InvalidOperationException("NpgsqlDataSource is required when CodeOnly is false.");
                }

                var loader = new PostgresTableLoader(dataSource,
                    opts.SchemaName,
                    opts.RemovedColumnPolicy,
                    opts.SyncStateTableName,
                    opts.NotifyChannel,
                    opts.AllowSchemaChanges);
                
                var result = await loader.SyncAllAsync(parsedTables, stoppingToken);
                logger.LogInformation(
                    "Database sync complete. Updated: [{Updated}], Skipped (unchanged): [{Skipped}], MaxVersion: {MaxVersion}",
                    string.Join(", ", result.UpdatedTables),
                    string.Join(", ", result.SkippedTables),
                    result.MaxVersion);
                

            }
            
            
            if(codeOutputDir is not null)
            {
                var tableMetadatas = new List<TableCodeMetadata>(parsedTables.Count);
                foreach(var schemaInfo in parsedTables)
                {
                    var metadata = CSharpRecordGenerator.BuildTableMetadata(schemaInfo);
                    tableMetadatas.Add(metadata);
                    var entityCode = CSharpRecordGenerator.GenerateEntityFileContent(
                        metadata,
                        opts.CodeNamespace,
                        opts.SchemaName);
                    var entityFilePath = Path.Combine(codeOutputDir, $"{metadata.ClassName}.g.cs");
                    await File.WriteAllTextAsync(entityFilePath, entityCode, stoppingToken);
                    logger.LogInformation("Generated C# record: {FilePath} (PK: {PrimaryKey}, SchemaFp: {SchemaFp})",
                        entityFilePath, 
                        metadata.KeyColumnName, 
                        metadata.SchemaFingerprint[..12]);
                }

                if (tableMetadatas.Count > 0)
                {
                    var contextCode = CSharpRecordGenerator.GenerateContextFileContent(
                        tableMetadatas,
                        opts.CodeNamespace,
                        opts.ContextClassName);
                    var contextFilePath = Path.Combine(codeOutputDir, $"{opts.ContextClassName}.g.cs");
                    await File.WriteAllTextAsync(contextFilePath, contextCode, stoppingToken);
                    logger.LogInformation("Generated GameDataContext: {FilePath}", contextFilePath);
                }
            
            }

            LogJsonDataLoaderCompletedSuccessfully();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogJsonDataLoaderWasCancelled();
        }
        catch (Exception ex)
        {
            LogAnUnhandledErrorOccurredWhileLoadingJsonData(ex);
            Environment.ExitCode = 1;
        }
        finally
        {
            appLifetime.StopApplication();
        }
    }

    [LoggerMessage(LogLevel.Information, "Starting JSON Data Loader. DataSourcePath: {SourceDir}, CodeOnly: {CodeOnly}")]
    partial void LogStartingJsonDataLoader(string sourceDir, bool codeOnly);

    [LoggerMessage(LogLevel.Warning, "Data source directory does not exist: {SourceDir}")]
    partial void LogDataSourceDirectoryDoesNotExistSourcedir(string sourceDir);

    [LoggerMessage(LogLevel.Information, "Found {Count} JSON file(s) to process")]
    partial void LogFoundCountJsonFileSToProcess(int count);

    [LoggerMessage(LogLevel.Information, "Processing file '{FileName}' -> target table '{TableName}'")]
    partial void LogProcessingFileFilenameTargetTableTablename(string fileName, string tableName);

    [LoggerMessage(LogLevel.Information, "Generated C# record: {FilePath} (PK: {PrimaryKey})")]
    partial void LogGeneratedCRecordFilepathPkPrimarykey(string filePath, string primaryKey);

    [LoggerMessage(LogLevel.Information, "Generated GameDataContext: {FilePath}")]
    partial void LogGeneratedGamedatacontextFilepath(string filePath);

    [LoggerMessage(LogLevel.Information, "JSON Data Loader completed successfully")]
    partial void LogJsonDataLoaderCompletedSuccessfully();

    [LoggerMessage(LogLevel.Warning, "JSON Data Loader was cancelled")]
    partial void LogJsonDataLoaderWasCancelled();

    [LoggerMessage(LogLevel.Critical, "An unhandled error occurred while loading JSON data")]
    partial void LogAnUnhandledErrorOccurredWhileLoadingJsonData(Exception exception);
}