using System.Collections.Generic;

namespace AVAParityCheck.Data;

public class TableSourceResult
{
    public string TableName { get; set; } = string.Empty;
    public bool IsView { get; set; }
    public List<string> SelectedColumns { get; set; } = new();
    public Dictionary<string, string> ColumnAliases { get; set; } = new();
}
