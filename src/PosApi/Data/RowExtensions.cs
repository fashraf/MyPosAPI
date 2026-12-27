namespace PosApi.Data;

/// <summary>Reading a column that may be missing from a row (a client database not yet migrated): null when absent.</summary>
public static class RowExtensions
{
    public static object? Field(this IDictionary<string, object?> row, string column) => row.TryGetValue(column, out var v) ? v : null;
}
