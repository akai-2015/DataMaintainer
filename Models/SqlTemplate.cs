using System.Globalization;
using System.Text.RegularExpressions;

namespace DataMaintainer.Models;

/// <summary>把 SQL 里的日期占位符替换成实际时间，避免每次手工改语句。</summary>
public static class SqlTemplate
{
    private static readonly Regex Token = new(@"\{(TODAY|YESTERDAY|TOMORROW|NOW|MONTH_START|YEAR_START|YEAR_MONTH)\}", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Expand(string sql, DateTime? now = null)
    {
        if (string.IsNullOrEmpty(sql)) return sql;

        var t = now ?? DateTime.Now;
        return Token.Replace(sql, m => m.Groups[1].Value.ToUpperInvariant() switch
        {
            "TODAY" => t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "YESTERDAY" => t.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "TOMORROW" => t.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "NOW" => t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            "MONTH_START" => new DateTime(t.Year, t.Month, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "YEAR_START" => new DateTime(t.Year, 1, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "YEAR_MONTH" => t.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            _ => m.Value
        });
    }
}
