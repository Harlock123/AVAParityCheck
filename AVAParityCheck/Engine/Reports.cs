using System.Globalization;
using System.Net;
using System.Text;

namespace AVAParityCheck.Engine;

/// <summary>
/// Values hidden from AI agents (and from CI logs) unless the person allows them: each word keeps its first letter
/// and the rest become stars, every digit becomes #, punctuation stays ("John Smith" → "J*** S****",
/// "1980-03-04" → "####-##-##"). The shape survives, which is what explains most differences.
/// </summary>
public static class Mask
{
    public static string Value(string? v)
    {
        if (string.IsNullOrEmpty(v)) return v ?? "";
        var sb = new StringBuilder(v.Length);
        var wordStart = true;
        foreach (var ch in v)
        {
            if (char.IsDigit(ch)) { sb.Append('#'); wordStart = false; }
            else if (char.IsLetter(ch)) { sb.Append(wordStart ? ch : '*'); wordStart = false; }
            else { sb.Append(ch); wordStart = true; }
        }
        return sb.ToString();
    }

    /// <summary>A value as shown: itself when values may be seen, masked when not.</summary>
    public static string Show(string? v, bool see) => see ? v ?? "" : Value(v);
}

/// <summary>The report: as text (the command line), as an Excel workbook (a summary sheet and a sheet per check) and as HTML.</summary>
public static class Report
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The command line's report: each check's verdict, counts and top classes; values masked unless <paramref name="values"/>.</summary>
    public static string Text(IReadOnlyList<CheckResult> results, bool values)
    {
        var sb = new StringBuilder();
        foreach (var r in results)
        {
            sb.Append(r.Verdict.PadRight(6)).Append(r.Name).Append('\n');
            sb.Append("      ").Append(r.Line()).Append('\n');
            if (r.Error == null)
            {
                sb.Append($"      Old {r.OldRows} rows, New {r.NewRows} rows, matched by {r.Matching}\n");
                foreach (var c in r.Classes.Take(8))
                {
                    sb.Append($"      {c.Id,-4} {c.Count,6}  {c.Label}{(c.Accepted ? " [accepted]" : "")}");
                    if (c.Examples.FirstOrDefault() is { } x) sb.Append($"   e.g. {Mask.Show(x.Key, values)}: \"{Mask.Show(x.Old, values)}\" → \"{Mask.Show(x.New, values)}\"");
                    sb.Append('\n');
                }
                if (r.Classes.Count > 8) sb.Append($"      … and {r.Classes.Count - 8} more classes\n");
                foreach (var w in r.Warnings.Take(5)) sb.Append("      note: ").Append(w).Append('\n');
            }
        }
        var failed = results.Count(r => !r.Pass);
        sb.Append($"\n{results.Count - failed} of {results.Count} check{(results.Count == 1 ? "" : "s")} passed.{(failed > 0 ? $" {failed} failed." : "")}\n");
        return sb.ToString();
    }

    public static void Write(string path, IReadOnlyList<CheckResult> results, string title)
    {
        if (Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase)) WriteXlsx(path, results, title);
        else if (Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm") File.WriteAllText(path, Html(results, title), new UTF8Encoding(false));
        else throw new NotSupportedException("A report is an .xlsx or .html file.");
    }

    // ───────────────────────────── Excel ─────────────────────────────

    public static void WriteXlsx(string path, IReadOnlyList<CheckResult> results, string title)
    {
        using var book = new ClosedXML.Excel.XLWorkbook();
        var sum = book.Worksheets.Add("Summary");
        sum.Cell(1, 1).Value = title;
        sum.Cell(1, 1).Style.Font.Bold = true;
        sum.Cell(1, 1).Style.Font.FontSize = 14;
        sum.Cell(2, 1).Value = $"{results.Count(r => r.Pass)} of {results.Count} checks passed · {DateTime.Now:yyyy-MM-dd HH:mm}";
        string[] head = ["Check", "Verdict", "Matching", "Old rows", "New rows", "Equal", "Differing", "Only in Old", "Only in New", "Accepted rows", "Classes", "Seconds", "Error"];
        for (var c = 0; c < head.Length; c++) { sum.Cell(4, c + 1).Value = head[c]; sum.Cell(4, c + 1).Style.Font.Bold = true; }
        var row = 5;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Summary" };
        foreach (var r in results)
        {
            object[] v = [r.Name, r.Verdict, r.Matching, r.OldRows, r.NewRows, r.Equal, r.Differing, r.OnlyOld, r.OnlyNew, r.AcceptedRows, r.Classes.Count, r.Seconds, r.Error ?? ""];
            for (var c = 0; c < v.Length; c++) sum.Cell(row, c + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(v[c]);
            sum.Cell(row, 2).Style.Fill.BackgroundColor = r.Pass ? ClosedXML.Excel.XLColor.FromHtml("#C6EFCE") : ClosedXML.Excel.XLColor.FromHtml("#FFC7CE");
            row++;
            CheckSheet(book, r, SheetName(r.Name, names));
        }
        sum.Columns().AdjustToContents();
        book.SaveAs(path);
    }

    private static string SheetName(string name, HashSet<string> used)
    {
        var clean = new string(name.Select(ch => "[]:*?/\\".Contains(ch) ? '_' : ch).ToArray());
        if (clean.Length > 28) clean = clean[..28];
        if (clean.Length == 0) clean = "Check";
        var n = clean;
        for (var i = 2; !used.Add(n); i++) n = $"{clean[..Math.Min(clean.Length, 26)]} {i}";
        return n;
    }

    private static void CheckSheet(ClosedXML.Excel.XLWorkbook book, CheckResult r, string name)
    {
        var s = book.Worksheets.Add(name);
        var bad = ClosedXML.Excel.XLColor.FromHtml("#FFC7CE");
        var ok = ClosedXML.Excel.XLColor.FromHtml("#FFF2CC");
        var y = 1;
        void Line(string text, bool bold = false) { s.Cell(y, 1).Value = text; s.Cell(y, 1).Style.Font.Bold = bold; y++; }
        Line($"{r.Name}: {r.Line()}", true);
        Line($"Old: {r.OldName} ({r.OldRows} rows) · New: {r.NewName} ({r.NewRows} rows) · matched by {r.Matching}");
        foreach (var w in r.Warnings) Line("Note: " + w);
        y++;
        Line("Difference classes", true);
        string[] ch = ["Id", "Column", "Kind", "Pattern", "Count", "Accepted", "Example key", "Old", "New"];
        for (var c = 0; c < ch.Length; c++) { s.Cell(y, c + 1).Value = ch[c]; s.Cell(y, c + 1).Style.Font.Bold = true; }
        y++;
        foreach (var c in r.Classes)
        {
            var x = c.Examples.FirstOrDefault();
            object[] v = [c.Id, c.Column, c.Kind, c.Parameter, c.Count, c.Accepted ? "yes" : "", x?.Key ?? "", x?.Old ?? "", x?.New ?? ""];
            for (var i = 0; i < v.Length; i++) s.Cell(y, i + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(v[i]);
            y++;
        }
        y++;
        if (r.Rows.Count > 0 && r.Columns.Count > 0)
        {
            Line("Differing rows (Old above New; changed cells shaded)", true);
            s.Cell(y, 1).Value = "Key";
            s.Cell(y, 2).Value = "Side";
            for (var c = 0; c < r.Columns.Count; c++) s.Cell(y, c + 3).Value = r.Columns[c];
            s.Row(y).Style.Font.Bold = true;
            y++;
            foreach (var d in r.Rows.Take(2000))
            {
                foreach (var (side, vals) in new[] { ("Old", d.Old), ("New", d.New) })
                {
                    s.Cell(y, 1).Value = d.Key;
                    s.Cell(y, 2).Value = side;
                    for (var c = 0; c < vals.Length; c++)
                    {
                        s.Cell(y, c + 3).Value = vals[c];
                        if (d.Changed.Contains(c)) s.Cell(y, c + 3).Style.Fill.BackgroundColor = d.Accepted.Contains(c) ? ok : bad;
                    }
                    y++;
                }
            }
            y++;
        }
        foreach (var (title, rows, cols) in new[] { ("Only in Old", r.OnlyOldRows, r.OldColumns), ("Only in New", r.OnlyNewRows, r.NewColumns) })
        {
            if (rows.Count == 0) continue;
            Line($"{title} ({rows.Count})", true);
            for (var c = 0; c < cols.Count; c++) s.Cell(y, c + 1).Value = cols[c];
            s.Row(y).Style.Font.Bold = true;
            y++;
            foreach (var o in rows.Take(2000))
            {
                for (var c = 0; c < o.Values.Length; c++) s.Cell(y, c + 1).Value = o.Values[c];
                y++;
            }
            y++;
        }
        foreach (var f in r.Files)
        {
            Line($"{f.Name}: {f.Status}{(f.Result is { } fr ? " · " + fr.Line() : "")}");
        }
        s.Columns(1, Math.Min(30, Math.Max(3, r.Columns.Count + 2))).AdjustToContents(1, Math.Min(y, 300));
    }

    // ───────────────────────────── HTML ─────────────────────────────

    public static string Html(IReadOnlyList<CheckResult> results, string title)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append($"<title>{E(title)}</title><style>");
        sb.Append("""
            :root{--bg:#fff;--fg:#1b1f24;--muted:#5b6470;--line:#d6dbe1;--pass:#1a7f37;--fail:#c62828;--diff:#ffd7d5;--acc:#fff2cc;--head:#f3f5f7}
            @media (prefers-color-scheme:dark){:root{--bg:#16181c;--fg:#e8eaed;--muted:#9aa3ad;--line:#343a42;--pass:#4cc26a;--fail:#ff6b6b;--diff:#5a2a2a;--acc:#4d4220;--head:#20242a}}
            body{background:var(--bg);color:var(--fg);font:14px/1.45 system-ui,-apple-system,Segoe UI,sans-serif;margin:0;padding:16px;max-width:1400px}
            h1{font-size:22px;margin:0 0 4px}h2{font-size:18px;margin:28px 0 6px}h3{font-size:15px;margin:16px 0 6px}
            .muted{color:var(--muted)}.pass{color:var(--pass);font-weight:700}.fail{color:var(--fail);font-weight:700}
            table{border-collapse:collapse;margin:6px 0 12px;font-size:13px}th,td{border:1px solid var(--line);padding:3px 8px;text-align:left;vertical-align:top}
            th{background:var(--head)}td.d{background:var(--diff)}td.a{background:var(--acc)}td.n{text-align:right;font-variant-numeric:tabular-nums}
            .wrap{overflow-x:auto}code{font-family:ui-monospace,Consolas,monospace}
            """);
        sb.Append("</style></head><body>");
        sb.Append($"<h1>{E(title)}</h1><p class=\"muted\">{results.Count(r => r.Pass)} of {results.Count} checks passed · {DateTime.Now:yyyy-MM-dd HH:mm}</p>");
        sb.Append("<div class=\"wrap\"><table><tr><th>Check</th><th>Verdict</th><th>Matching</th><th>Old rows</th><th>New rows</th><th>Equal</th><th>Differing</th><th>Only in Old</th><th>Only in New</th></tr>");
        foreach (var r in results)
            sb.Append($"<tr><td><a href=\"#c{results.ToList().IndexOf(r)}\">{E(r.Name)}</a></td><td class=\"{(r.Pass ? "pass" : "fail")}\">{r.Verdict}</td><td>{r.Matching}</td><td class=n>{r.OldRows}</td><td class=n>{r.NewRows}</td><td class=n>{r.Equal}</td><td class=n>{r.Differing}</td><td class=n>{r.OnlyOld}</td><td class=n>{r.OnlyNew}</td></tr>");
        sb.Append("</table></div>");
        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            sb.Append($"<h2 id=\"c{i}\">{E(r.Name)} <span class=\"{(r.Pass ? "pass" : "fail")}\">{r.Verdict}</span></h2>");
            sb.Append($"<p>{E(r.Line())}<br><span class=\"muted\">Old: {E(r.OldName)} ({r.OldRows} rows) · New: {E(r.NewName)} ({r.NewRows} rows) · matched by {r.Matching}</span></p>");
            foreach (var w in r.Warnings) sb.Append($"<p class=\"muted\">Note: {E(w)}</p>");
            if (r.ColumnCounts.Count > 0)
            {
                sb.Append("<h3>Differences per column</h3><div class=\"wrap\"><table><tr><th>Column</th><th>Differing cells</th></tr>");
                foreach (var (c, n) in r.ColumnCounts.Where(x => x.Value > 0).OrderByDescending(x => x.Value)) sb.Append($"<tr><td>{E(c)}</td><td class=n>{n}</td></tr>");
                sb.Append("</table></div>");
            }
            if (r.Classes.Count > 0)
            {
                sb.Append("<h3>Difference classes</h3><div class=\"wrap\"><table><tr><th>Id</th><th>Column</th><th>Kind</th><th>Pattern</th><th>Count</th><th>Examples</th></tr>");
                foreach (var c in r.Classes)
                    sb.Append($"<tr><td>{c.Id}</td><td>{E(c.Column)}</td><td>{E(c.Kind.Replace('_', ' '))}{(c.Accepted ? " (accepted)" : "")}</td><td>{E(c.Parameter)}</td><td class=n>{c.Count}</td><td>{string.Join("<br>", c.Examples.Take(3).Select(x => $"<code>{E(x.Key)}</code>: “{E(x.Old)}” → “{E(x.New)}”"))}</td></tr>");
                sb.Append("</table></div>");
            }
            if (r.Rows.Count > 0 && r.Columns.Count > 0)
            {
                sb.Append($"<h3>Differing rows ({r.Differing}{(r.Rows.Count < r.Differing ? $", first {r.Rows.Count}" : "")})</h3><div class=\"wrap\"><table><tr><th>Key</th><th></th>");
                foreach (var c in r.Columns) sb.Append($"<th>{E(c)}</th>");
                sb.Append("</tr>");
                foreach (var d in r.Rows.Take(1000))
                    foreach (var (side, vals) in new[] { ("Old", d.Old), ("New", d.New) })
                    {
                        sb.Append($"<tr><td>{E(d.Key)}</td><td class=\"muted\">{side}</td>");
                        for (var c = 0; c < vals.Length; c++)
                            sb.Append($"<td{(d.Changed.Contains(c) ? d.Accepted.Contains(c) ? " class=a" : " class=d" : "")}>{E(vals[c])}</td>");
                        sb.Append("</tr>");
                    }
                sb.Append("</table></div>");
            }
            foreach (var (t, rows, cols) in new[] { ("Only in Old", r.OnlyOldRows, r.OldColumns), ("Only in New", r.OnlyNewRows, r.NewColumns) })
            {
                if (rows.Count == 0) continue;
                sb.Append($"<h3>{t} ({rows.Count})</h3><div class=\"wrap\"><table><tr>");
                foreach (var c in cols) sb.Append($"<th>{E(c)}</th>");
                sb.Append("</tr>");
                foreach (var o in rows.Take(1000)) sb.Append("<tr>" + string.Concat(o.Values.Select(v => $"<td>{E(v)}</td>")) + "</tr>");
                sb.Append("</table></div>");
            }
            if (r.Files.Count > 0)
            {
                sb.Append("<h3>Files</h3><div class=\"wrap\"><table><tr><th>File</th><th>Paired</th><th>Compared as</th><th>Result</th></tr>");
                foreach (var f in r.Files) sb.Append($"<tr><td>{E(f.Name)}</td><td>{E(f.Status)}</td><td>{f.Mode}</td><td>{E(f.Result?.Line() ?? "")}</td></tr>");
                sb.Append("</table></div>");
            }
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    public static string Number(double d) => d.ToString("0.##", Inv);
}
