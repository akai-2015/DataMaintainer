using System.Globalization;

namespace DataMaintainer.Services;

/// <summary>
/// 定时采集的时间点规则：一天里自己定几个时刻去采集（默认 4 个），相邻两点至少隔 1 小时。
/// 规则存在这里一处，设置窗校验、主窗调度、各处提示都调它，避免口径不一致。
/// </summary>
public static class CollectSchedule
{
    /// <summary>一轮至少要有几个时间点（加班一天有 6 次卡，4 个点才能覆盖到）。</summary>
    public const int MinPoints = 4;

    /// <summary>相邻两个时间点最少间隔（分钟）。</summary>
    public const int MinGapMinutes = 60;

    /// <summary>错过时间点后多久之内还算「补采一次」（程序刚启动、机器刚唤醒）。</summary>
    public const int CatchUpMinutes = 30;

    public static readonly string[] Default = { "08:20", "12:10", "17:40", "21:40" };

    /// <summary>"7:5" / "07:05" / "0705" / "705" 都认，返回当天第几分钟；不合法返回 null。</summary>
    public static int? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var raw = text.Trim().Replace("：", ":").Replace(".", ":").Replace("点", ":").Replace("分", "");
        if (raw.Contains(':'))
        {
            var parts = raw.Split(':', StringSplitOptions.RemoveEmptyEntries);
            // 允许 HH:mm 与 HH:mm:ss（秒直接忽略，比较用不到）
            if (parts.Length == 0 || parts.Length > 3) return null;
            if (!int.TryParse(parts[0], out var h) || h is < 0 or > 23) return null;
            var m = 0;
            if (parts.Length >= 2 && (!int.TryParse(parts[1], out m) || m is < 0 or > 59)) return null;
            if (parts.Length == 3 && (!int.TryParse(parts[2], out var s) || s is < 0 or > 59)) return null;
            return h * 60 + m;
        }
        if (!raw.All(char.IsDigit)) return null;
        return raw.Length switch
        {
            1 or 2 => int.TryParse(raw, out var h2) && h2 is >= 0 and <= 23 ? h2 * 60 : null,
            3 => int.TryParse(raw[..1], out var h3) && int.TryParse(raw[1..], out var m3) && m3 is >= 0 and <= 59
                ? h3 * 60 + m3 : null,
            4 => int.TryParse(raw[..2], out var h4) && int.TryParse(raw[2..], out var m4) && h4 is >= 0 and <= 23 && m4 is >= 0 and <= 59
                ? h4 * 60 + m4 : null,
            _ => null
        };
    }

    public static string Format(int minutes) =>
        string.Create(CultureInfo.InvariantCulture, $"{minutes / 60:00}:{minutes % 60:00}");

    /// <summary>清洗：转成合法 HH:mm、去重、按时间排序；不合法的丢掉。</summary>
    public static List<string> Normalize(IEnumerable<string>? times)
    {
        var minutes = new SortedSet<int>();
        if (times is not null)
            foreach (var t in times)
                if (Parse(t) is { } v)
                    minutes.Add(v);
        return minutes.Select(Format).ToList();
    }

    /// <summary>校验规则：至少 4 个、相邻间隔 ≥ 60 分钟。ok=false 时 message 直接可以给用户看。</summary>
    public static (bool Ok, string Message) Validate(IReadOnlyList<string> normalized)
    {
        if (normalized.Count < MinPoints)
            return (false, $"至少要 {MinPoints} 个时间点（现在 {normalized.Count} 个）。加班一天有 6 次打卡，点太少会漏看。");

        for (var i = 1; i < normalized.Count; i++)
        {
            var prev = Parse(normalized[i - 1])!.Value;
            var cur = Parse(normalized[i])!.Value;
            var gap = cur - prev;
            if (gap < MinGapMinutes)
                return (false, $"{normalized[i - 1]} 和 {normalized[i]} 只隔 {gap} 分钟，相邻两个时间点要至少隔 {MinGapMinutes} 分钟。");
        }
        return (true, "");
    }

    /// <summary>下一次该采的时刻（今天还没到的那个；都过了就是明天第一个）。</summary>
    public static DateTime? Next(DateTime now, IReadOnlyList<string> normalized)
    {
        if (normalized.Count == 0) return null;
        foreach (var t in normalized)
        {
            if (Parse(t) is not { } v) continue;
            var at = now.Date.AddMinutes(v);
            if (at > now) return at;
        }
        return now.Date.AddDays(1).AddMinutes(Parse(normalized[0]) ?? 0);
    }

    /// <summary>刚刚过去的那个时刻（含 CatchUpMinutes 补采窗口内），没有就 null。</summary>
    public static (DateTime At, string Label)? Due(DateTime now, IReadOnlyList<string> normalized, ISet<string> doneKeys)
    {
        foreach (var t in normalized)
        {
            if (Parse(t) is not { } v) continue;
            var at = now.Date.AddMinutes(v);
            var late = (now - at).TotalMinutes;
            if (late < 0 || late > CatchUpMinutes) continue;
            var key = now.ToString("yyyyMMdd") + t;
            if (doneKeys.Contains(key)) continue;
            return (at, t);
        }
        return null;
    }

    public static string Key(DateTime at, string label) => at.ToString("yyyyMMdd") + label;

    /// <summary>一句话描述，用在导航底部和页面副标题：06:20 / 12:10 / 17:40 / 21:40。</summary>
    public static string Describe(IReadOnlyList<string> normalized) =>
        normalized.Count == 0 ? "未设置" : string.Join(" / ", normalized);
}
