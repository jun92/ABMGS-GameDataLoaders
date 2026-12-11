using System.Globalization;
using System.Runtime.Intrinsics.Arm;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using JsonLoader.Enums;

namespace JsonLoader;

public static class TableFingerprintCalculator
{
    public static string ComputeSchemaFingerprint(
        string tableName,
        string primaryKeyColumn,
        IReadOnlyDictionary<string, ColumnData> columns)
    {
        var sb = new StringBuilder();
        sb.Append("table:").Append(tableName.Trim().ToLowerInvariant()).Append('\n');
        sb.Append("pk: ").Append(primaryKeyColumn.Trim().ToLowerInvariant()).Append('\n');

        foreach (var col in columns.Values.OrderBy(c => c.Name, StringComparer.InvariantCultureIgnoreCase))
        {
            sb.Append("col: ").Append(col.Name.Trim().ToLowerInvariant()).Append('|')
                .Append(col.Type).Append('|')
                .Append(col.IsNullable ? "null" : "notnull");
            if (col.Type == ColumnType.Json)
            {
                sb.Append('|').Append(BuildJsonShapeSignature(col.Values));
            }

            sb.Append('\n');
        }
        return Sha256Hex(sb.ToString());
    }

    public static string ComputeContentHash(IReadOnlyDictionary<string, ColumnData> columns)
    {
        var orderedCols = columns.Values
            .OrderBy(c => c.Name, StringComparer.InvariantCultureIgnoreCase)
            .ToList();
        var rowCount = orderedCols.Count;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        
        void Append(string text) => hasher.AppendData(Encoding.UTF8.GetBytes(text));
        
        foreach(var col in orderedCols)
        {
            Append(col.Name.Trim().ToLowerInvariant());
            Append(":");
            Append(col.Type.ToString());
            Append(";");
        }
        Append("\n");
        for (var row = 0; row < rowCount; row++)
        {
            foreach (var col in orderedCols)
            {
                var val = col.Values[row];
                if (val is null)
                {
                    Append("\0NULL\x1f");
                }
                else
                {
                    var formatted = val switch
                    {
                        float f => f.ToString("R", CultureInfo.InvariantCulture),
                        double d => d.ToString("R", CultureInfo.InvariantCulture),
                        bool b => b ? "true" : "false",
                        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                        _ => val.ToString() ?? string.Empty
                    };
                    Append(formatted);
                    Append("\x1f");
                }
            }
            Append("\x1e");
        }
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static string BuildJsonShapeSignature(List<object?> rawValues)
    {
        var paths = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var raw in rawValues.OfType<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            using var doc = JsonDocument.Parse(raw);
            CollectJsonShape("$", doc.RootElement, paths);
        }
        var sb = new StringBuilder();
        foreach (var (path, kinds) in paths)
        {
            sb.Append(path).Append('=').Append(string.Join(',', kinds)).Append(';');
        }
        return sb.ToString();
    }

    private static void CollectJsonShape(
        string path,
        JsonElement element,
        SortedDictionary<string, SortedSet<string>> paths)
    {
        if (!paths.TryGetValue(path, out var kinds))
        {
            kinds = new SortedSet<string>(StringComparer.Ordinal);
            paths[path] = kinds;
        }
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                kinds.Add("obj");
                foreach(var prop in element.EnumerateObject())
                    CollectJsonShape($"{path}.{prop.Name}", prop.Value, paths);
                break;
            case JsonValueKind.Array:
                kinds.Add("arr");
                foreach (var item in element.EnumerateArray())
                    CollectJsonShape($"{path}[]", item, paths);
                break;
            case JsonValueKind.Number:
                kinds.Add(element.TryGetInt64(out _) ? "int" : "num");
                break;
            default:
                kinds.Add(element.ValueKind.ToString().ToLowerInvariant());
                break;
            
        }
    }

    private static string Sha256Hex(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}