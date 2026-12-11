using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using JsonLoader.Enums;

namespace JsonLoader;

public static class JsonTableParser
{
    public static TableSchemaInfo ParseFile(
        string dataFilePath, 
        string? schemaDirectory = null)
    {
        if(!File.Exists(dataFilePath))
            throw new FileNotFoundException($"Data file not found: {dataFilePath} ");
        
        var tableName = Path.GetFileNameWithoutExtension(dataFilePath);
        var (primaryKey, overrides) = LoadTableSchema(dataFilePath, schemaDirectory);
        
        using var stream = File.OpenRead(dataFilePath);
        using var document = JsonDocument.Parse(stream);
        
        var columns = new Dictionary<string, ColumnData>(StringComparer.OrdinalIgnoreCase);
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            int rowIndex = 0;
            foreach (var element in root.EnumerateArray())
            {
                if(element.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"Not Json ojects at row number [{rowIndex}]");
                ProcessRow(element, columns, overrides, rowIndex);
                rowIndex++;
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            ProcessRow(root, columns, overrides, 0);
        }
        else
        {
            throw new InvalidOperationException("Json root should be an object({}) or object array([{}]).");
        }

        NormalizeValues(columns);
        ValidatePrimaryKey(tableName, primaryKey, columns);
        var schemaFingerprint = TableFingerprintCalculator.ComputeSchemaFingerprint(
            tableName, primaryKey, columns);
        var contentHash = TableFingerprintCalculator.ComputeContentHash(columns);
        return new TableSchemaInfo
        {
            TableName = tableName,
            PrimaryKeyColumn = primaryKey,
            Columns = columns,
            SchemaFingerprint = schemaFingerprint,
            ContentHash = contentHash,
        };

    }

    private static (string PrimaryKey, Dictionary<string, ColumnType> Overrides) LoadTableSchema(
        string dataFilePath,
        string? schemaDirectory = null)
    {
        var overrides = new Dictionary<string, ColumnType>(StringComparer.OrdinalIgnoreCase);
        var baseDir = Path.GetDirectoryName(dataFilePath) ?? string.Empty;
        var targetSchemaDir = schemaDirectory ?? Path.Combine(baseDir, "Schemas");
        var schemaFilePath = Path.Combine(targetSchemaDir, Path.GetFileName(dataFilePath));
        if (!File.Exists(schemaFilePath))
        {
            throw new  FileNotFoundException($"Schema file not found: {schemaFilePath} ");
        }
        var jsonText = File.ReadAllText(schemaFilePath);

        var config = JsonSerializer.Deserialize<TableSchemaConfig>(jsonText, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        if (config is null || string.IsNullOrWhiteSpace(config.PrimaryKey))
        {
            throw new  InvalidOperationException("Schema config file contains no primary key");
        }

        if (config.Columns is not null)
        {
            foreach(var (colName, typeName)  in config.Columns)
            {
                if (Enum.TryParse<ColumnType>(typeName, ignoreCase: true, out var parsedType) &&
                    parsedType != ColumnType.Unknown)
                {
                    overrides[colName] = parsedType;
                }
                else
                {
                    throw new InvalidOperationException($"Wrong schema type");
                }
            }
        }
        return (config.PrimaryKey.Trim(), overrides);
    }

    private static void ValidatePrimaryKey(
        string tableName, 
        string primaryKey, 
        Dictionary<string, ColumnData> columns)
    {
        if (!columns.TryGetValue(primaryKey, out var pkCol))
        {
            throw new InvalidOperationException(
                $"Configured primaryKey '{primaryKey}' does not exist in table '{tableName}'. " +
                $"Available columns: [{string.Join(", ", columns.Keys)}]");  
        }

        if (pkCol.Type is not (ColumnType.Integer or ColumnType.Text))
        {
            throw new InvalidOperationException(
                $"Primary key column '{pkCol.Name}' in table '{tableName}' has unsupported key type '{pkCol.Type}'. " +
                "Only Integer or Text columns can be used as a primary key.");
        }

        if (pkCol.IsNullable)
        {
            throw new InvalidOperationException($"Primary key column '{pkCol.Name}' in table '{tableName}' contains null values.");
        }
        var seenKeys = new HashSet<object>();
        for (var i = 0; i < pkCol.Values.Count; i++)
        {
            var val = pkCol.Values[i] ?? throw new InvalidOperationException($"Primary key column '{pkCol.Name}' in table '{tableName}' has null at row [{i}].");
            if (!seenKeys.Add(val))
            {
                throw new InvalidOperationException($"Duplicate primary key value '{val}' found in column '{pkCol.Name}' of table '{tableName}' at row [{i}].");
            }
        }
        
    }

    private static void ProcessRow(
        JsonElement row,
        Dictionary<string, ColumnData> columns,
        Dictionary<string, ColumnType> overrides,
        int rowIndex)
    {
        var seenColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var property in row.EnumerateObject())
        {
            var colName = property.Name;
            seenColumns.Add(colName);

            if (!columns.TryGetValue(colName, out var colData))
            {
                var hasOverride = overrides.TryGetValue(colName, out var overrideType);
                colData = new ColumnData
                {
                    Name = colName,
                    Type = hasOverride ? overrideType : ColumnType.Unknown,
                    IsOverriden = hasOverride,
                };
                if (rowIndex > 0)
                {
                    colData.IsNullable = true;
                    for (int i = 0; i < rowIndex; i++) colData.Values.Add(null);
                }
                columns[colName] = colData;
            }

            var (inferredType, rawValue) = ExtractValue(property.Value);

            if (!colData.IsOverriden) colData.Type = MergeType(colData.Type, inferredType);
            if (rawValue is null) colData.IsNullable = true;
            colData.Values.Add(rawValue);
        }

        foreach (var (colName, colData) in columns)
        {
            if (!seenColumns.Contains(colName))
            {
                colData.IsNullable = true;
                colData.Values.Add(null);
            }
        }
    }

    private static (ColumnType Type, object? Value) ExtractValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => (ColumnType.Unknown, null),
            JsonValueKind.True => (ColumnType.Boolean, true),
            JsonValueKind.False => (ColumnType.Boolean, false),
            JsonValueKind.Number => element.TryGetInt64(out var longVal)
                ? (ColumnType.Integer, longVal)
                : (ColumnType.Double, element.GetDouble()),
            JsonValueKind.String => (ColumnType.Text, element.GetString()),
            JsonValueKind.Object or JsonValueKind.Array => (ColumnType.Json, element.GetRawText()),
            _ => (ColumnType.Text, element.GetRawText())
        };
    }

    private static ColumnType MergeType(ColumnType current, ColumnType incoming)
    {
        if (incoming == ColumnType.Unknown) return current;
        if (current == ColumnType.Unknown) return incoming;
        if (current == incoming) return current;

        if ((current == ColumnType.Integer && incoming == ColumnType.Double) ||
            (current == ColumnType.Double && incoming == ColumnType.Integer))
        {
            return ColumnType.Double;
        }

        if (current == ColumnType.Json || incoming == ColumnType.Json) return ColumnType.Json;
        return ColumnType.Text;
    }

    private static void NormalizeValues(Dictionary<string, ColumnData> columns)
    {
        foreach (var col in columns.Values)
        {
            if (col.Type == ColumnType.Unknown) col.Type = ColumnType.Text;

            for (int i = 0; i < col.Values.Count; i++)
            {
                var val = col.Values[i];
                if (val is null) continue;
                col.Values[i] = col.Type switch
                {
                    ColumnType.Boolean => Convert.ToBoolean(val, CultureInfo.InvariantCulture),
                    ColumnType.Integer => Convert.ToInt64(val, CultureInfo.InvariantCulture),
                    ColumnType.Float => Convert.ToSingle(val, CultureInfo.InvariantCulture),
                    ColumnType.Double => Convert.ToDouble(val, CultureInfo.InvariantCulture),
                    ColumnType.Text => Convert.ToString(val, CultureInfo.InvariantCulture),
                    ColumnType.Json => val is string s ? s : JsonSerializer.Serialize(val),
                    _ => val
                };
            }
        }
    }
}