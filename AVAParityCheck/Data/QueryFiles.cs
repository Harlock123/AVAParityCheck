using System.Text.Json;

namespace AVAParityCheck.Data;

/// <summary>
/// AVAQueryBuilder's <c>.qry</c> files, read to run their query: the saved entities turned back into the SELECT
/// they make (by <see cref="QueryBuilder"/>, copied from AVAQueryBuilder with <see cref="Dialect"/>), in the dialect of
/// the engine the file names. A file carries its connection string too.
/// </summary>
public static class QueryFiles
{
    public static QueryFile Read(string path) =>
        JsonSerializer.Deserialize<QueryFile>(File.ReadAllText(path)) ?? throw new InvalidDataException($"{Path.GetFileName(path)} isn't an AVAQueryBuilder query.");

    public static object? Metadata(EntityState e) => e.EntityType switch
    {
        "Table" => e.TableSource,
        "Lookup" => e.ConnectedSource,
        "Limiter" => e.Limiter,
        "Filter" => e.Filter,
        "Sorting" => e.Sorting,
        "Derived" => e.Derived,
        "Distinct" => e.Distinct,
        "CaseWhen" => e.CaseWhen,
        "GroupBy" => e.GroupBy,
        _ => null
    };

    /// <summary>The query's SQL for <paramref name="engine"/> (by default the engine it was saved for).</summary>
    public static string Sql(QueryFile file, DbEngine? engine = null) =>
        QueryBuilder.BuildQuery(file.Entities.Select(Metadata), engine ?? file.Engine);
}
