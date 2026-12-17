using System.IO;
using System.Text.Json;
using DataMaintainer.Models;
using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

/// <summary>
/// 「处理」的后台版：不打开 HR 客户端，直接按 HR 的班次口径把打卡正本折成日台帐写进 timer_list。
/// 规则与 HR 一致：按班次时段（timer_class_def 的 beg_time_i / end_time_i）分段算实际出勤分钟，
/// 每段按「段内首末卡」计，封顶为该段时长；整段没卡的记缺勤分钟；首卡晚于上班记迟到、末卡早于下班记早退。
/// 为了安全：
/// 1) 默认只补 timer_list 里还没有的人（不动 HR 已经处理过的行）；
/// 2) 写入前把要动的行备份成 json，可一键回滚；
/// 3) 写入的行 create_user_id = 'dm'，跟 HR 的 'auto' 区分开，随时能筛出来。
/// </summary>
public static class HrProcessService
{
    public sealed class PlanRow
    {
        public string EmpId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Card { get; init; } = "";
        public string DeptId { get; init; } = "";
        public string ClassId { get; init; } = "1";
        public string GroupId { get; init; } = "";
        public string On1 { get; init; } = "";
        public string Off1 { get; init; } = "";
        public string On2 { get; init; } = "";
        public string Off2 { get; init; } = "";
        public string On3 { get; init; } = "";
        public string Off3 { get; init; } = "";
        /// <summary>当天这张人打卡几次 / 其中几张落进班次窗口（有效卡）。</summary>
        public int Punches { get; init; }
        public int Valid { get; init; }
        /// <summary>没落进任何班次窗口的卡，如 12:02 12:05（不参与工时）。</summary>
        public string UnusedText { get; init; } = "";
        public string CardsText => Punches == 0 ? "—" : $"{Valid}/{Punches}";
        public string Unused => UnusedText == "" ? "—" : UnusedText;
        public int Total { get; init; }
        public int Late { get; init; }
        public int Early { get; init; }
        public int Absent { get; init; }
        /// <summary>timer_list 里已有该人该日（HR 已处理）。</summary>
        public bool Exists { get; init; }
        public string ExistingTotal { get; init; } = "";
        public string ExistingBy { get; init; } = "";

        /// <summary>这条是「在职但当天没打卡」补出来的缺勤行。</summary>
        public bool AbsentRow { get; init; }

        /// <summary>timer_list 里那行是本工具自己写的（create_user_id = dm），可以重算覆盖。</summary>
        public bool ExistingOwn => ExistingBy == "dm";

        /// <summary>上班-下班（第一段的上班卡到最后一段的下班卡，缺哪头就留空）。</summary>
        public string Span
        {
            get
            {
                var off = Off3 != "" ? Off3 : Off2 != "" ? Off2 : Off1;
                return $"{Hhmm(On1)}-{(off == "" ? "—" : Hhmm(off))}";
            }
        }
        public string Hours => (Total / 60d).ToString("0.00");
        public string Diff => Exists ? (int.TryParse(ExistingTotal, out var t) ? (Total - t).ToString("+#;-#;0") : "—") : "";

        private static string Hhmm(string raw) =>
            raw.Length >= 4 ? $"{raw[..2]}:{raw.Substring(2, 2)}" : (raw == "" ? "—" : raw);
    }

    public sealed class Plan
    {
        public string Day { get; init; } = "";
        public string ClassName { get; init; } = "";
        public List<PlanRow> Rows { get; init; } = new();
        public string Error { get; init; } = "";

        public int ToWrite => Rows.Count(x => !x.Exists);
        public int Skipped => Rows.Count(x => x.Exists);
        public int Owned => Rows.Count(x => x.ExistingOwn);
        public int AbsentCount => Rows.Count(x => x.AbsentRow);
        /// <summary>当天真打了卡的人数（不含补出来的缺勤行）。</summary>
        public int PunchCount => Rows.Count(x => !x.AbsentRow);
        /// <summary>台账里已有、且是 HR 自己处理的。</summary>
        public int HrCount => Rows.Count(x => x.Exists && !x.ExistingOwn);
        /// <summary>这一天是否已结账（结账后才判缺勤、补缺勤行）。</summary>
        public bool Finalized { get; init; }
        public int Compared => Rows.Count(x => x.Exists && x.Diff != "");
        public string Summary => Error != ""
            ? Error
            : $"{PunchCount:N0} 人打卡（台账里没有 {ToWrite:N0} 条可补）" +
              (Finalized ? $"，补缺勤 {AbsentCount:N0} 行" : "，还没结账不判缺勤") +
              $"，台账里已有 {Skipped:N0} 行（本工具 {Owned:N0} / HR {HrCount:N0}）。";
    }

    public sealed class ApplyResult
    {
        public int Inserted { get; init; }
        public int Updated { get; init; }
        public int Failed { get; init; }
        public string BackupFile { get; init; } = "";
        public string Error { get; init; } = "";
        /// <summary>写进旧系统「处理请求日志」(timer_rec_process_log) 的批次流水号，0 = 没写。</summary>
        public int LogId { get; init; }
        public string Summary => Error != ""
            ? Error
            : $"已写入 {Inserted:N0} 行" + (Updated > 0 ? $"、更新 {Updated:N0} 行" : "") +
              (Failed > 0 ? $"、失败 {Failed:N0} 行" : "") +
              (LogId > 0 ? $"；旧系统处理日志已登记 流水 {LogId}" : "") +
              (BackupFile != "" ? $"；写入前的备份：{BackupFile}" : "");
    }

    // ---------- 试算 ----------

    /// <summary>日账（timer_list）里某天已经落了什么：给「日账」页看，确认 HR/本工具到底写进去没有。</summary>
    public sealed record LedgerRow(
        string EmpId, string Name, string Dept, string Day,
        string On1, string Off1, string On2, string Off2, string On3, string Off3,
        int Total, int Late, int Early, int Absent, string Result, string By, int Punches, string Cls)
    {
        /// <summary>落进班次窗口的卡张数（上班/下班有值就算）。</summary>
        public int ValidCards =>
            Has(On1) + Has(Off1) + Has(On2) + Has(Off2) + Has(On3) + Has(Off3);

        private static int Has(string s) => s == "" || s == "—" ? 0 : 1;

        /// <summary>「6/8」= 8 次卡里有 6 次落在班次窗口内，其余 2 次是无效卡。</summary>
        public string CardsText => Punches == 0 ? "—" : $"{ValidCards}/{Punches}";
    }

    public static async Task<List<LedgerRow>> LedgerRowsAsync(AppConfig config, string day, CancellationToken ct)
    {
        var cs = AttendanceService.ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs)) return new List<LedgerRow>();

        var list = new List<LedgerRow>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        const string sql = """
            select l.emp_id, isnull(e.name,''), isnull(d.dept_name, isnull(l.dept_id,'')),
                   isnull(l.on_time_1,''), isnull(l.off_time_1,''), isnull(l.on_time_2,''), isnull(l.off_time_2,''),
                   isnull(l.on_time_3,''), isnull(l.off_time_3,''),
                   isnull(l.total_minute,0), isnull(l.on_late_minute,0), isnull(l.off_early_minute,0),
                   isnull(l.absent_minute,0), isnull(l.process_result,''), isnull(l.create_user_id,''),
                   isnull(p.c,0), isnull(cd.name,'')
              from timer_list l
              left join emp e on e.emp_id = l.emp_id
              left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d
                     on d.dept_id = l.dept_id
              left join (select card_no, mark_date, count(*) c from timer_original_rec
                          where mark_date = @d group by card_no, mark_date) p
                     on p.card_no = l.card_no and p.mark_date = l.class_date
              left join timer_class_def cd on cd.class_id = l.class_id
             where l.class_date = @d
             order by d.dept_name, l.emp_id
            """;
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@d", day);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new LedgerRow(
                r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? "" : r.GetString(2),
                day,
                Clock(r.IsDBNull(3) ? "" : r.GetString(3)),
                Clock(r.IsDBNull(4) ? "" : r.GetString(4)),
                Clock(r.IsDBNull(5) ? "" : r.GetString(5)),
                Clock(r.IsDBNull(6) ? "" : r.GetString(6)),
                Clock(r.IsDBNull(7) ? "" : r.GetString(7)),
                Clock(r.IsDBNull(8) ? "" : r.GetString(8)),
                r.IsDBNull(9) ? 0 : Convert.ToInt32(r.GetValue(9)),
                r.IsDBNull(10) ? 0 : Convert.ToInt32(r.GetValue(10)),
                r.IsDBNull(11) ? 0 : Convert.ToInt32(r.GetValue(11)),
                r.IsDBNull(12) ? 0 : Convert.ToInt32(r.GetValue(12)),
                r.IsDBNull(13) ? "" : r.GetString(13).Trim(),
                r.IsDBNull(14) ? "" : r.GetString(14).Trim(),
                r.IsDBNull(15) ? 0 : Convert.ToInt32(r.GetValue(15)),
                r.IsDBNull(16) ? "" : r.GetString(16).Trim()));
        }
        return list;
    }

    /// <summary>
    /// 「日账」页用：按日期区间 + 部门 + 工号/姓名 查 timer_list。
    /// 不传部门/关键字就是全部；只用一次查询，最多取 limit 行（默认 3000）。
    /// </summary>
    public static async Task<List<LedgerRow>> LedgerRangeAsync(AppConfig config, string from, string to,
        string deptId, string keyword, int limit, CancellationToken ct)
    {
        var cs = AttendanceService.ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs)) return new List<LedgerRow>();

        var list = new List<LedgerRow>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        const string sql = """
            select top (@n) l.emp_id, isnull(e.name,''), isnull(d.dept_name, isnull(l.dept_id,'')),
                   isnull(l.on_time_1,''), isnull(l.off_time_1,''), isnull(l.on_time_2,''), isnull(l.off_time_2,''),
                   isnull(l.on_time_3,''), isnull(l.off_time_3,''),
                   isnull(l.total_minute,0), isnull(l.on_late_minute,0), isnull(l.off_early_minute,0),
                   isnull(l.absent_minute,0), isnull(l.process_result,''), isnull(l.create_user_id,''),
                   isnull(l.class_date,''), isnull(p.c,0), isnull(cd.name,'')
              from timer_list l
              left join emp e on e.emp_id = l.emp_id
              left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d
                     on d.dept_id = l.dept_id
              left join (select card_no, mark_date, count(*) c from timer_original_rec
                          where mark_date >= @f and mark_date <= @t group by card_no, mark_date) p
                     on p.card_no = l.card_no and p.mark_date = l.class_date
              left join timer_class_def cd on cd.class_id = l.class_id
             where l.class_date >= @f and l.class_date <= @t
               and (@dept = '' or l.dept_id = @dept)
               and (@kw = '' or l.emp_id like @kw or e.name like @kw)
             order by l.class_date desc, d.dept_name, l.emp_id
            """;
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 90 };
        cmd.Parameters.AddWithValue("@n", Math.Clamp(limit, 1, 20000));
        cmd.Parameters.AddWithValue("@f", from);
        cmd.Parameters.AddWithValue("@t", to);
        cmd.Parameters.AddWithValue("@dept", deptId ?? "");
        cmd.Parameters.AddWithValue("@kw", string.IsNullOrWhiteSpace(keyword) ? "" : "%" + keyword.Trim() + "%");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var day = r.IsDBNull(15) ? "" : r.GetString(15).Trim();
            list.Add(new LedgerRow(
                r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? "" : r.GetString(2),
                day.Length == 8 ? $"{day[..4]}-{day.Substring(4, 2)}-{day.Substring(6, 2)}" : day,
                Clock(r.IsDBNull(3) ? "" : r.GetString(3)),
                Clock(r.IsDBNull(4) ? "" : r.GetString(4)),
                Clock(r.IsDBNull(5) ? "" : r.GetString(5)),
                Clock(r.IsDBNull(6) ? "" : r.GetString(6)),
                Clock(r.IsDBNull(7) ? "" : r.GetString(7)),
                Clock(r.IsDBNull(8) ? "" : r.GetString(8)),
                r.IsDBNull(9) ? 0 : Convert.ToInt32(r.GetValue(9)),
                r.IsDBNull(10) ? 0 : Convert.ToInt32(r.GetValue(10)),
                r.IsDBNull(11) ? 0 : Convert.ToInt32(r.GetValue(11)),
                r.IsDBNull(12) ? 0 : Convert.ToInt32(r.GetValue(12)),
                r.IsDBNull(13) ? "" : r.GetString(13).Trim(),
                r.IsDBNull(14) ? "" : r.GetString(14).Trim(),
                r.IsDBNull(16) ? 0 : Convert.ToInt32(r.GetValue(16)),
                r.IsDBNull(17) ? "" : r.GetString(17).Trim()));
        }
        return list;
    }

    /// <summary>台账里的时刻是 HHMMSS 字符串（075700），显示成 07:57。</summary>
    private static string Clock(string raw) =>
        raw.Length >= 4 ? $"{raw[..2]}:{raw.Substring(2, 2)}" : (raw == "" ? "—" : raw);

    /// <summary>这一天该不该结账：过去的日期已结，今天要等 20:00 之后（白班下班）才算缺勤。</summary>
    public static bool IsFinalized(string day) =>
        DateTime.TryParseExact(day, "yyyyMMdd", null,
            System.Globalization.DateTimeStyles.None, out var d)
            ? d.Date < DateTime.Today || (d.Date == DateTime.Today && DateTime.Now.Hour >= 20)
            : true;

    public static async Task<Plan> PreviewAsync(
        AppConfig config, string day, bool includeExisting, CancellationToken ct,
        bool includeAbsent = true, bool finalize = true)
    {
        var cs = AttendanceService.ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs))
            return new Plan { Day = day, Error = "没配置考勤数据库连接。" };

        try
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync(ct);

            var classes = await LoadClassesAsync(conn, cs, ct);
            var assign = await LoadAssignAsync(conn, day, ct);
            var existing = await LoadExistingAsync(conn, day, ct);
            var punches = await LoadPunchesAsync(conn, day, ct);
            var emps = await LoadEmpsAsync(conn, ct);
            // 辅助分组 → 默认班次（A 职员 白班 / B 员工 六天制 / E 夜班 …）：没个人排班的人按组来，职员不会被挑到夜班
            var rules = await GroupShiftService.RulesAsync(cs, ct);
            var aux = await GroupShiftService.MapAsync(conn, ct);
            var holidays = await WageService.RangeAsync(cs, day, day, ct);
            var isHoliday = holidays.TryGetValue(day, out var hol) && hol.Kind == "H";

            var rows = new List<PlanRow>();
            foreach (var (empId, times) in punches)
            {
                var emp = emps.GetValueOrDefault(empId);
                if (emp is null) continue;

                // 有排班按排班；排的是「#」（自动匹配）或没排班，先看辅助分组的默认班次，
                // 组的默认班次跟当天打卡完全对不上（比如职员临时上了夜班）再去挑最吻合的班次
                var gid = aux.GetValueOrDefault(empId) ?? "";
                var rule = gid == "" ? null : rules.GetValueOrDefault(gid);
                var def = ShiftService.ResolveFor(assign.GetValueOrDefault(empId) ?? "", rule?.ClassId ?? "",
                    classes.Values, times, config.Attendance.GraceMinutes);

                var calc = Calc(def, times, config.Attendance.GraceMinutes);
                var has = existing.TryGetValue(empId, out var old);

                rows.Add(new PlanRow
                {
                    EmpId = empId,
                    Name = emp.Name,
                    Card = emp.Card,
                    DeptId = emp.DeptId,
                    ClassId = def.ClassId,
                    GroupId = has && old!.GroupId != "" ? old.GroupId : emp.GroupId,
                    On1 = calc.On1, Off1 = calc.Off1, On2 = calc.On2, Off2 = calc.Off2,
                    On3 = calc.On3, Off3 = calc.Off3,
                    Punches = calc.Punches, Valid = calc.Valid, UnusedText = calc.Unused,
                    Total = calc.Total, Late = calc.Late, Early = calc.Early,
                    // 当天还没下班就不算缺勤（不然中午跑一遍，全厂都成缺勤）
                    Absent = finalize ? calc.Absent : 0,
                    Exists = has,
                    ExistingTotal = has ? old!.Total.ToString() : "",
                    ExistingBy = has ? old!.By : ""
                });
            }

            // 补缺勤：在职、有卡号、最近 7 天打过卡或当天安排了班次，但今天一张卡都没有的人
            // （只在这一天结账时补，不然中午一跑就把还没上班的人记成缺勤）
            // 国假、或者这天本来就不是他那一组的工作日（职员周日、员工周日）不判缺勤。
            var dayDate = DateTime.TryParseExact(day, "yyyyMMdd", null,
                System.Globalization.DateTimeStyles.None, out var dd) ? dd.Date : DateTime.Today;
            if (includeAbsent && finalize && !isHoliday)
            {
                var recent = await LoadRecentPunchersAsync(conn, day, 7, ct);
                foreach (var (empId, emp) in emps)
                {
                    if (punches.ContainsKey(empId)) continue;
                    if (string.IsNullOrWhiteSpace(emp.Card)) continue;
                    if (!recent.Contains(empId) && !assign.ContainsKey(empId)) continue;

                    var gid2 = aux.GetValueOrDefault(empId) ?? "";
                    var rule2 = gid2 == "" ? null : rules.GetValueOrDefault(gid2);
                    if (rule2 is not null && !GroupShiftService.IsWorkDay(rule2.WorkDays, dayDate)) continue;

                    var def = ShiftService.ResolveFor(assign.GetValueOrDefault(empId) ?? "", rule2?.ClassId ?? "",
                        classes.Values, new List<int>(), config.Attendance.GraceMinutes);
                    var calc = Calc(def, new List<int>(), config.Attendance.GraceMinutes);
                    var has = existing.TryGetValue(empId, out var old);
                    rows.Add(new PlanRow
                    {
                        EmpId = empId,
                        Name = emp.Name,
                        Card = emp.Card,
                        DeptId = emp.DeptId,
                        ClassId = def.ClassId,
                        GroupId = has && old!.GroupId != "" ? old.GroupId : emp.GroupId,
                        Total = 0, Late = 0, Early = 0, Absent = calc.Absent,
                        Exists = has,
                        ExistingTotal = has ? old!.Total.ToString() : "",
                        ExistingBy = has ? old!.By : "",
                        AbsentRow = true
                    });
                }
            }

            var list = includeExisting ? rows : rows.Where(r => !r.Exists).ToList();
            return new Plan
            {
                Day = day,
                ClassName = classes.TryGetValue("1", out var c1) ? c1.Name : "",
                Finalized = finalize,
                Rows = list.OrderBy(r => r.DeptId).ThenBy(r => r.EmpId).ToList()
            };
        }
        catch (Exception ex)
        {
            return new Plan { Day = day, Error = "试算失败：" + ex.Message };
        }
    }

    // ---------- 写入 ----------

    public static async Task<ApplyResult> ApplyAsync(
        AppConfig config, string day, IReadOnlyList<PlanRow> rows, bool overwrite, CancellationToken ct,
        bool recomputeOwn = true)
    {
        var cs = AttendanceService.ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs))
            return new ApplyResult { Error = "没配置考勤数据库连接。" };
        if (rows.Count == 0)
            return new ApplyResult { Error = "没有要写的行。" };

        // 能写谁：台账里没有的（新增）、overwrite 时连 HR 的一起、或者本工具自己写过的行（重算覆盖）
        var target = rows.Where(r => !r.Exists || overwrite || (recomputeOwn && r.ExistingOwn)).ToList();
        if (target.Count == 0)
            return new ApplyResult { Error = "这些人在台账里都已经有了（HR 处理过），按设置不动。" };

        var backupDir = Path.Combine(AppContext.BaseDirectory, "Backups", "timer_list");
        Directory.CreateDirectory(backupDir);
        var backupFile = Path.Combine(backupDir, $"timer_list-{day}-{DateTime.Now:HHmmss}.json");

        var inserted = 0;
        var updated = 0;
        var failed = 0;
        var logId = 0;
        var done = new List<PlanRow>();
        var started = DateTime.Now;

        try
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync(ct);

            // 备份：先是这些人的旧行（可能为空）
            var old = new List<object>();
            foreach (var r in target)
            {
                var snap = await SnapshotAsync(conn, day, r.EmpId, ct);
                if (snap is not null) old.Add(snap);
            }
            await File.WriteAllTextAsync(backupFile,
                JsonSerializer.Serialize(new { day, at = DateTime.Now.ToString("s"), rows = old },
                    new JsonSerializerOptions { WriteIndented = true }), ct);

            var now = DateTime.Today.ToString("yyyyMMdd");

            foreach (var r in target)
            {
                try
                {
                    var affected = await UpsertAsync(conn, day, now, r, overwrite, ct);
                    if (affected == 1) { if (r.Exists) updated++; else inserted++; }
                    if (affected == 1) done.Add(r);
                }
                catch
                {
                    failed++;
                }
            }

            // 旧客户端「打卡记录日常处理 → 处理请求日志」读的是 timer_rec_process_log，
            // 只写 timer_list 不会在那儿留痕，所以这里补一条批次（HR 跑一次处理就写一条）。
            if (done.Count > 0)
            {
                try
                {
                    var use = (int)Math.Round((DateTime.Now - started).TotalSeconds);
                    logId = await WriteProcessLogAsync(conn, day, now, done, use, ct);
                }
                catch
                {
                    logId = 0;
                }
            }

            return new ApplyResult { Inserted = inserted, Updated = updated, Failed = failed, BackupFile = backupFile, LogId = logId };
        }
        catch (Exception ex)
        {
            return new ApplyResult { Error = "写入失败：" + ex.Message, Inserted = inserted, Updated = updated, Failed = failed, BackupFile = backupFile };
        }
    }

    /// <summary>把最近一次「后台处理」写的行删掉（只删 create_user_id='dm' 的行）。</summary>
    public static async Task<int> RollbackAsync(AppConfig config, string day, CancellationToken ct)
    {
        var cs = AttendanceService.ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs)) return -1;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "delete from timer_list where class_date = @d and create_user_id = 'dm'", conn) { CommandTimeout = 120 };
        cmd.Parameters.AddWithValue("@d", day);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// 旧客户端「打卡记录日常处理」下方那张「处理请求日志」读的是 timer_rec_process_log：
    /// HR 每跑一次处理写一条（rec_id 自增、state='C' 处理完毕、beg/end/process_date 是处理的日期区间、
    /// use_time 是耗时秒数），明细人员写 timer_rec_process_emp。以前本工具只写 timer_list，
    /// 所以旧系统日志里看不到今天有没有处理过 —— 这里按同一口径补一条批次。
    /// 创建人用专用账号 'dm'（用户管理里叫「数据维护助手」），跟 HR 的 admin / 002 区分得开。
    /// </summary>
    private static async Task<int> WriteProcessLogAsync(
        SqlConnection conn, string day, string createDate, IReadOnlyList<PlanRow> rows, int useSeconds, CancellationToken ct)
    {
        var now = DateTime.Now;
        const string sql = """
            if not exists(select 1 from mup_user where user_id = 'dm')
              insert into mup_user (user_id, user_name, pwd, emp_id, unit_id, is_admin, state,
                                    can_chg_pwd, ask_chg_pwd, frame_can_choose, frame_id, note_info, create_user_id)
              values ('dm', N'数据维护助手', (select pwd from mup_user where user_id = '002'), '', '',
                      'N', 'A', 'Y', 'N', 'Y', 'frame_hrm', N'数据维护助手自动补账', 'admin');

            declare @rid int;
            select @rid = isnull(max(rec_id), 0) + 1 from timer_rec_process_log;
            insert into timer_rec_process_log
                (rec_id, beg_date, end_date, company_id, dept_id, group_id, emp_id, source_id,
                 create_date, create_time, create_user_id, process_date, process_time, use_time, state)
            values (@rid, @day, @day, '', '', '', '', '',
                 @cd, @ct, 'dm', @day, @pt, @use, 'C');
            select @rid;
            """;

        int rid;
        await using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 })
        {
            cmd.Parameters.AddWithValue("@day", day);
            cmd.Parameters.AddWithValue("@cd", createDate);
            cmd.Parameters.AddWithValue("@ct", now.ToString("HHmmss"));
            cmd.Parameters.AddWithValue("@pt", DateTime.Now.ToString("HHmmss"));
            cmd.Parameters.AddWithValue("@use", useSeconds < 0 ? 0 : useSeconds);
            var o = await cmd.ExecuteScalarAsync(ct);
            rid = o is null ? 0 : Convert.ToInt32(o);
        }
        if (rid <= 0) return 0;

        // 批次的人员明细：分批拼 values，一批 200 个参数以内。
        foreach (var chunk in rows.Chunk(200))
        {
            var ps = new List<string>();
            await using var ec = new SqlCommand { Connection = conn, CommandTimeout = 60 };
            for (var i = 0; i < chunk.Length; i++)
            {
                ps.Add($"(@e{i}, @rid)");
                ec.Parameters.AddWithValue($"@e{i}", chunk[i].EmpId);
            }
            ec.Parameters.AddWithValue("@rid", rid);
            ec.CommandText = $"insert into timer_rec_process_emp (emp_id, rec_id) values {string.Join(",", ps)}";
            await ec.ExecuteNonQueryAsync(ct);
        }

        return rid;
    }

    private static async Task<int> UpsertAsync(
        SqlConnection conn, string day, string createDate, PlanRow r, bool overwrite, CancellationToken ct)
    {
        // 台账里已经有这个人：只在允许覆盖、或那行本来是本工具写的（dm）时才更新；
        // 没有：插入一行。@pr 是「结果」码，旧系统日账按它显示缺勤（C），跟 HR 的口径对齐。
        // 列清单、取值口径都跟 HR 自己处理出来的一行一模一样（对照 20261214 的 auto 行），
        // 差别只有 create_user_id='dm'：旧客户端的日台帐/考勤档案/报表都按这些列显示，
        // 数值列留 NULL 会让「应出勤天数/实际出勤天数/计算结果」空着，看着像没数据。
        // n1..n8 / s1 / note_info 是旧客户端「功能→日账记录脚本运行」算出来的（数值一..数值八），
        // 更新时一律不动，否则每点一次「写入台账」就把脚本算好的结果清回 0。
        const string sql = """
            if exists(select 1 from timer_list where class_date=@d and emp_id=@emp)
            begin
              update timer_list set
                 card_no=@card, class_id=@cls, dept_id=@dept, group_id=@grp, create_date=@cd, create_user_id='dm',
                 on_date='', on_time_1=@on1, off_time_1=@off1, on_time_2=@on2, off_time_2=@off2,
                 on_time_3=@on3, off_time_3=@off3,
                 total_minute=@total, on_late_minute=@late, off_early_minute=@early, absent_minute=@absent,
                 process_result=@pr, manual_result_id=@pr, manual_result_val=@mrv,
                 manual_result_id2='', manual_result_val2=0,
                 n1=isnull(n1,0), n2=isnull(n2,0), n3=isnull(n3,0), n4=isnull(n4,0),
                 n5=isnull(n5,0), n6=isnull(n6,0), n7=isnull(n7,0), n8=isnull(n8,0),
                 s1=isnull(s1,''), note_info=isnull(note_info,''),
                 adjust_flag=0, overtime_minute=0, factor_overtime_minute=0
               where class_date=@d and emp_id=@emp and (@over=1 or create_user_id='dm');
              select @@rowcount;
            end
            else
            begin
              insert into timer_list
                 (emp_id, class_date, card_no, class_id, dept_id, group_id, create_date, create_user_id,
                  on_date, on_time_1, off_time_1, on_time_2, off_time_2, on_time_3, off_time_3,
                  total_minute, on_late_minute, off_early_minute, absent_minute,
                  process_result, manual_result_id, manual_result_val, manual_result_id2, manual_result_val2,
                  note_info, s1, n1, n2, n3, n4, n5, n6, n7, n8,
                  adjust_flag, overtime_minute, factor_overtime_minute)
              values (@emp, @d, @card, @cls, @dept, @grp, @cd, 'dm',
                  '', @on1, @off1, @on2, @off2, @on3, @off3,
                  @total, @late, @early, @absent,
                  @pr, @pr, @mrv, '', 0,
                  '', '', 0, 0, 0, 0, 0, 0, 0, 0,
                  0, 0, 0);
              select 1;
            end
            """;

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@emp", r.EmpId);
        cmd.Parameters.AddWithValue("@d", day);
        cmd.Parameters.AddWithValue("@card", r.Card);
        cmd.Parameters.AddWithValue("@cls", r.ClassId);
        cmd.Parameters.AddWithValue("@dept", r.DeptId);
        cmd.Parameters.AddWithValue("@grp", r.GroupId);
        cmd.Parameters.AddWithValue("@cd", createDate);
        cmd.Parameters.AddWithValue("@on1", r.On1);
        cmd.Parameters.AddWithValue("@off1", r.Off1);
        cmd.Parameters.AddWithValue("@on2", r.On2);
        cmd.Parameters.AddWithValue("@off2", r.Off2);
        cmd.Parameters.AddWithValue("@on3", r.On3);
        cmd.Parameters.AddWithValue("@off3", r.Off3);
        cmd.Parameters.AddWithValue("@total", r.Total);
        cmd.Parameters.AddWithValue("@late", r.Late);
        cmd.Parameters.AddWithValue("@early", r.Early);
        cmd.Parameters.AddWithValue("@absent", r.Absent);
        cmd.Parameters.AddWithValue("@pr", r.Absent > 0 ? "C" : "");
        // HR 的口径：manual_result_val 存「结果对应的小时数」，缺勤行放缺勤小时（4.0 / 8.0），正常行 0
        cmd.Parameters.AddWithValue("@mrv", Math.Round(r.Absent / 60.0, 2));
        cmd.Parameters.AddWithValue("@over", overwrite ? 1 : 0);
        var o = await cmd.ExecuteScalarAsync(ct);
        return o is null ? 0 : Convert.ToInt32(o);
    }

    private static string Hhmm(string raw) => raw.Length >= 4 ? raw[..4] : raw;

    private static async Task<Dictionary<string, object>?> SnapshotAsync(
        SqlConnection conn, string day, string empId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("select * from timer_list where class_date=@d and emp_id=@e", conn)
        { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@d", day);
        cmd.Parameters.AddWithValue("@e", empId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var dict = new Dictionary<string, object?>();
        for (var i = 0; i < r.FieldCount; i++) dict[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i)?.ToString();
        return dict!;
    }

    // ---------- 数据装载 ----------

    private sealed class EmpRow
    {
        public string EmpId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Card { get; init; } = "";
        public string DeptId { get; init; } = "";
        public string GroupId { get; init; } = "";
    }

    private static async Task<Dictionary<string, ShiftService.ShiftDef>> LoadClassesAsync(
        SqlConnection conn, string cs, CancellationToken ct)
    {
        var list = await ShiftService.LoadAsync(cs, ct);
        var map = list.Where(d => d.Segs.Count > 0)
                      .GroupBy(d => d.ClassId, StringComparer.OrdinalIgnoreCase)
                      .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        if (!map.ContainsKey("1")) map["1"] = ShiftService.Fallback();
        return map;
    }
    private static async Task<Dictionary<string, string>> LoadAssignAsync(SqlConnection conn, string day, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqlCommand(
            "select emp_id, class_id from timer_class_emp where class_date=@d", conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@d", day);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var e = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            var c = r.IsDBNull(1) ? "" : r.GetString(1).Trim();
            if (e != "" && c != "") map[e] = c;
        }
        return map;
    }

    private sealed class OldRow
    {
        public int Total { get; init; }
        public string By { get; init; } = "";
        public string GroupId { get; init; } = "";
    }

    private static async Task<Dictionary<string, OldRow>> LoadExistingAsync(SqlConnection conn, string day, CancellationToken ct)
    {
        var map = new Dictionary<string, OldRow>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqlCommand(
            "select emp_id, isnull(total_minute,0), isnull(create_user_id,''), isnull(group_id,'') from timer_list where class_date=@d",
            conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@d", day);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var e = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            if (e == "") continue;
            map[e] = new OldRow
            {
                Total = r.IsDBNull(1) ? 0 : Convert.ToInt32(r.GetValue(1)),
                By = r.IsDBNull(2) ? "" : r.GetString(2).Trim(),
                GroupId = r.IsDBNull(3) ? "" : r.GetString(3).Trim()
            };
        }
        return map;
    }

    private static async Task<Dictionary<string, List<int>>> LoadPunchesAsync(SqlConnection conn, string day, CancellationToken ct)
    {
        var map = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        const string sql = """
            select e.emp_id, a.mark_time
              from timer_original_rec a
              join emp e on e.emp_card_no = a.card_no
             where a.mark_date = @d
            """;
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.AddWithValue("@d", day);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var e = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            if (e == "") continue;
            var t = r.IsDBNull(1) ? "" : r.GetString(1).Trim();
            var m = AttendanceService.ParseClock(t, -1);
            if (m < 0) continue;
            if (!map.TryGetValue(e, out var list)) map[e] = list = new List<int>();
            list.Add(m);
        }
        foreach (var k in map.Keys.ToList()) map[k] = map[k].OrderBy(x => x).ToList();
        return map;
    }

    /// <summary>最近 N 天（不含当天）打过卡的人：用来判断谁还算「在岗」，别把长期请假/外派的人补成缺勤。</summary>
    private static async Task<HashSet<string>> LoadRecentPunchersAsync(
        SqlConnection conn, string day, int backDays, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!DateTime.TryParseExact(day, "yyyyMMdd", null,
                System.Globalization.DateTimeStyles.None, out var d))
            return set;
        var from = d.AddDays(-backDays).ToString("yyyyMMdd");
        var to = d.AddDays(-1).ToString("yyyyMMdd");
        const string sql = """
            select distinct e.emp_id
              from timer_original_rec a
              join emp e on e.emp_card_no = a.card_no
             where a.mark_date between @f and @t
            """;
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.AddWithValue("@f", from);
        cmd.Parameters.AddWithValue("@t", to);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            if (id != "") set.Add(id);
        }
        return set;
    }

    private static async Task<Dictionary<string, EmpRow>> LoadEmpsAsync(SqlConnection conn, CancellationToken ct)
    {
        var map = new Dictionary<string, EmpRow>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqlCommand(
            "select emp_id, isnull(name,''), isnull(emp_card_no,''), isnull(dept_id,''), isnull(cross_group_id,'') " +
            "from emp where isnull(state,'') <> 'F'", conn) { CommandTimeout = 120 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            if (id == "") continue;
            map[id] = new EmpRow
            {
                EmpId = id,
                Name = r.IsDBNull(1) ? "" : r.GetString(1).Trim(),
                Card = r.IsDBNull(2) ? "" : r.GetString(2).Trim(),
                DeptId = r.IsDBNull(3) ? "" : r.GetString(3).Trim(),
                GroupId = r.IsDBNull(4) ? "" : r.GetString(4).Trim()
            };
        }
        return map;
    }

    private static string Str(SqlDataReader r, string col)
    {
        try
        {
            var i = r.GetOrdinal(col);
            return r.IsDBNull(i) ? "" : r.GetValue(i)?.ToString()?.Trim() ?? "";
        }
        catch { return ""; }
    }

    // ---------- 核心算法 ----------

    private sealed record CalcResult(string On1, string Off1, string On2, string Off2, string On3, string Off3,
        int Total, int Late, int Early, int Absent, int Punches, int Valid, string Unused);

    /// <summary>
    /// 按「班次窗口」折当天的打卡（ShiftService.Match）：每段的上班卡取窗口内最早一张、下班卡取窗口内最晚一张，
    /// 一张卡只用一次，落在所有窗口之外的记「无效卡」不参与工时。
    /// 以前是「第 1、2 张卡给第一段，第 3、4 张给第二段」，中午 12:00 连打 4 次卡就会被当成第二段的上下班，
    /// 工时和迟到早退全乱；现在按班次窗口归类就不会。
    /// 支持 3 段（6 次卡），写 timer_list 的 on_time_1..3 / off_time_1..3。
    /// </summary>
    private static CalcResult Calc(ShiftService.ShiftDef def, List<int> times, int grace)
    {
        var m = ShiftService.Match(def, times, grace);
        string At(int i, bool off) => i < m.Segs.Count ? (off ? m.Segs[i].Off : m.Segs[i].On) : "";
        return new CalcResult(
            At(0, false), At(0, true),
            At(1, false), At(1, true),
            At(2, false), At(2, true),
            m.Total, m.Late, m.Early, m.Absent, m.Punches, m.Used.Count, m.UnusedText);
    }
}
