using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

/// <summary>
/// 正班 / 加班拆分与倍率（只在日账里显示，不写 HR 的加班字段）。
///
/// 口径（按老板定的）：
///   平日（周一~周五）：每天 8 小时以内算正班，超出的按 1.5 倍算加班；
///   周六、周日：整天算加班，2 倍（员工六天制也是这个口径——周六出勤先记加班，钱按 2 倍给）；
///   国假：整天算加班，3 倍；国假日期读本工具自己的节假日表 <c>dm_holiday</c>；
///   调休上班（周末补班）：按平日口径算。
///
/// 为什么不用 HR 的 timer_holiday：那张表是空的，旧系统也没往里填；而且它没有「调休上班」这种标记，
/// 直接把周六当 2 倍会把补班那天算错，所以节假日放在自己的表里维护（日账 → 节假日）。
/// </summary>
public static class WageService
{
    /// <summary>8 小时 = 480 分钟的基准正班。</summary>
    public const int BaseMinutes = 480;

    public sealed class Holiday
    {
        public string Day { get; init; } = "";
        public string Name { get; set; } = "";
        /// <summary>H = 国假（3 倍）；W = 调休上班（按平日算）。</summary>
        public string Kind { get; set; } = "H";

        public string DayText => Day.Length == 8 ? $"{Day[..4]}-{Day.Substring(4, 2)}-{Day.Substring(6, 2)}" : Day;
        public string KindText => Kind == "W" ? "调休上班" : "国假 3 倍";
    }

    /// <summary>一天拆出来的钱：正班分钟、加班分钟、加班倍率。</summary>
    public readonly record struct PaySplit(int RegularMin, int OtMin, double Factor)
    {
        public string RegularText => RegularMin > 0 ? (RegularMin / 60d).ToString("0.00") : "—";
        public string OtText => OtMin > 0 ? (OtMin / 60d).ToString("0.00") : "—";
        public string FactorText => OtMin > 0 ? "×" + Factor.ToString("0.#") : "—";
    }

    private const string Ddl = """
        if object_id('dm_holiday') is null
        begin
          create table dm_holiday(
            day         char(8)     not null primary key,
            name        nvarchar(40) not null default '',
            kind        char(1)     not null default 'H',
            create_date char(8)     not null default '');
        end
        """;

    public static async Task EnsureAsync(string cs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cs)) return;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(Ddl, conn) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>区间内的节假日（键 = yyyyMMdd）。</summary>
    public static async Task<Dictionary<string, Holiday>> RangeAsync(string cs, string from, string to,
        CancellationToken ct)
    {
        var map = new Dictionary<string, Holiday>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(cs)) return map;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using (var ddl = new SqlCommand(Ddl, conn) { CommandTimeout = 60 })
            await ddl.ExecuteNonQueryAsync(ct);

        await using var cmd = new SqlCommand(
            "select day, isnull(name,''), isnull(kind,'H') from dm_holiday where day >= @f and day <= @t order by day",
            conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@f", from);
        cmd.Parameters.AddWithValue("@t", to);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var d = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            if (d == "") continue;
            map[d] = new Holiday
            {
                Day = d,
                Name = r.IsDBNull(1) ? "" : r.GetString(1).Trim(),
                Kind = r.IsDBNull(2) || r.GetString(2).Trim() == "" ? "H" : r.GetString(2).Trim()
            };
        }
        return map;
    }

    /// <summary>节假日维护窗口用：最近两年的全部记录。</summary>
    public static async Task<List<Holiday>> AllAsync(string cs, CancellationToken ct)
    {
        var list = new List<Holiday>();
        if (string.IsNullOrWhiteSpace(cs)) return list;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using (var ddl = new SqlCommand(Ddl, conn) { CommandTimeout = 60 })
            await ddl.ExecuteNonQueryAsync(ct);
        await using var cmd = new SqlCommand(
            "select day, isnull(name,''), isnull(kind,'H') from dm_holiday order by day desc", conn)
        { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new Holiday
            {
                Day = r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                Name = r.IsDBNull(1) ? "" : r.GetString(1).Trim(),
                Kind = r.IsDBNull(2) || r.GetString(2).Trim() == "" ? "H" : r.GetString(2).Trim()
            });
        return list;
    }

    public static async Task<string> SaveAsync(string cs, string day, string name, string kind, CancellationToken ct)
    {
        if (day.Length != 8 || !day.All(char.IsDigit)) return "日期要写成 yyyyMMdd。";
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using (var ddl = new SqlCommand(Ddl, conn) { CommandTimeout = 60 })
            await ddl.ExecuteNonQueryAsync(ct);
        const string sql = """
            if exists(select 1 from dm_holiday where day=@d)
              update dm_holiday set name=@n, kind=@k where day=@d;
            else
              insert into dm_holiday(day, name, kind, create_date)
              values(@d, @n, @k, convert(char(8), getdate(), 112));
            """;
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@d", day);
        cmd.Parameters.AddWithValue("@n", name ?? "");
        cmd.Parameters.AddWithValue("@k", kind == "W" ? "W" : "H");
        await cmd.ExecuteNonQueryAsync(ct);
        return "";
    }

    public static async Task<int> DeleteAsync(string cs, string day, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("delete from dm_holiday where day=@d", conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@d", day);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>一天的实际出勤拆成正班 + 加班。节假日表没填就只按周六/周日区分。</summary>
    public static PaySplit Split(int totalMin, DateTime day, Holiday? holiday)
    {
        if (totalMin <= 0) return new PaySplit(0, 0, 1.5);

        if (holiday is { Kind: "H" })
            return new PaySplit(0, totalMin, 3);

        // 调休上班（W）按平日算
        var weekend = holiday is null && (day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday);
        if (weekend)
            return new PaySplit(0, totalMin, 2);

        var regular = Math.Min(totalMin, BaseMinutes);
        var ot = Math.Max(0, totalMin - BaseMinutes);
        return new PaySplit(regular, ot, 1.5);
    }
}
