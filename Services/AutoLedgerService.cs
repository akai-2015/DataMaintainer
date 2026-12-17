using DataMaintainer.Models;

namespace DataMaintainer.Services;

/// <summary>
/// 日账（HR 的 timer_list）自动处理。
///
/// 背景：HR 客户端里那个「打卡记录日常处理」是人工点的，文件/进程一停，日账就整天是空的——
/// 打卡照样进 timer_original_rec，但日账里看不到人，考勤和工资就对不上。
/// 这里按固定的时间点（默认 12:10 / 17:45 / 21:50 / 00:20）自己折一遍：
///   1) 本工具自己写过（create_user_id = 'dm'）的行重算覆盖 —— 早上写的只有上班卡，下午要按最新的卡重算；
///   2) 台账里没有的人补进来；
///   3) 在职、有卡、最近打过卡但今天一张卡都没有的人，补一行缺勤（跟 HR 处理出来的人数对齐）。
/// HR 自己处理过的行（auto）默认一律不动，除非在「处理」窗口里勾了覆盖。
/// </summary>
public static class AutoLedgerService
{
    public sealed class Result
    {
        public string Day { get; init; } = "";
        public int Inserted { get; init; }
        public int Updated { get; init; }
        public int Absent { get; init; }
        public int Punched { get; init; }
        public string Error { get; init; } = "";

        public string Summary => Error != ""
            ? Error
            : $"{Fmt(Day)} 打卡 {Punched:N0} 人，写进日账 新增 {Inserted:N0} / 重算 {Updated:N0}" +
              (Absent > 0 ? $"，补缺勤 {Absent:N0} 行" : "");
    }

    private static string Fmt(string d) =>
        d is { Length: 8 } ? $"{d[..4]}-{d.Substring(4, 2)}-{d.Substring(6, 2)}" : d;

    /// <summary>
    /// 处理某一天，返回写了几行。overwriteHr=true 连 HR 处理过的行也重算（默认不动）；
    /// finalize=false 表示这一天还没下班：只算已打的卡，不判缺勤、不补缺勤行。
    /// </summary>
    public static async Task<Result> RunAsync(
        AppConfig config, string day, bool includeAbsent, CancellationToken ct,
        bool overwriteHr = false, bool finalize = true)
    {
        var plan = await HrProcessService.PreviewAsync(config, day, includeExisting: true, ct, includeAbsent, finalize);
        if (plan.Error != "")
            return new Result { Day = day, Error = plan.Error };
        if (plan.Rows.Count == 0)
            return new Result { Day = day, Error = $"{Fmt(day)} 没有打卡记录，也没什么可补的。" };

        var apply = await HrProcessService.ApplyAsync(config, day, plan.Rows, overwriteHr, ct, recomputeOwn: true);
        if (apply.Error != "")
            return new Result { Day = day, Error = apply.Error };

        return new Result
        {
            Day = day,
            Inserted = apply.Inserted,
            Updated = apply.Updated,
            Absent = plan.Rows.Count(r => r.AbsentRow && (!r.Exists || r.ExistingOwn)),
            Punched = plan.Rows.Count(r => !r.AbsentRow)
        };
    }
}
