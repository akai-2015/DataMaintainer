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
        public int Total { get; init; }
        public int Late { get; init; }
        public int Early { get; init; }
        public int Absent { get; init; }
        /// <summary>timer_list 里已有该人该日（HR 已处理）。</summary>
        public bool Exists { get; init; }
        public string ExistingTotal { get; init; } = "";
        public string ExistingBy { get; init; } = "";

        /// <summary>上班-下班（第一段的上班卡到最后一段的下班卡，缺哪头就留空）。</summary>
        public string Span
        {
            get
            {
                var off = Off2 != "" ? Off2 : Off1;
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
        public int Compared => Rows.Count(x => x.Exists && x.Diff != "");
        public string Summary => Error != ""
            ? Error
            : $"今天有打卡 {Rows.Count:N0} 人：{ToWrite:N0} 人台账里还没有（可补），{Skipped:N0} 人 HR 已处理（默认不动）。";
    }

    public sealed class ApplyResult
    {
        public int Inserted { get; init; }
        public int Updated { get; init; }
        public int Failed { get; init; }
        public string BackupFile { get; init; } = "";
        public string Error { get; init; } = "";
        public string Summary => Error != ""
            ? Error
            : $"已写入 {Inserted:N0} 行" + (Updated > 0 ? $"、更新 {Updated:N0} 行" : "") +
              (Failed > 0 ? $"、失败 {Failed:N0} 行" : "") + (BackupFile != "" ? $"；写入前的备份：{BackupFile}" : "");
    }

    // ---------- 试算 ----------

    public static async Task<Plan> PreviewAsync(AppConfig config, string day, bool includeExisting, CancellationToken ct)
    {
        var cs = AttendanceService.ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs))
            return new Plan { Day = day, Error = "没配置考勤数据库连接。" };

        try
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync(ct);

            var classes = await LoadClassesAsync(conn, ct);
            var assign = await LoadAssignAsync(conn, day, ct);
            var existing = await LoadExistingAsync(conn, day, ct);
            var punches = await LoadPunchesAsync(conn, day, ct);
            var emps = await LoadEmpsAsync(conn, ct);

            var rows = new List<PlanRow>();
            foreach (var (empId, times) in punches)
            {
                var emp = emps.GetValueOrDefault(empId);
                if (emp is null) continue;

                var classId = assign.GetValueOrDefault(empId) ?? "1";
                var def = classes.GetValueOrDefault(classId) ?? classes["1"];

                var calc = Calc(def, times);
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
                    Total = calc.Total, Late = calc.Late, Early = calc.Early, Absent = calc.Absent,
                    Exists = has,
                    ExistingTotal = has ? old!.Total.ToString() : "",
                    ExistingBy = has ? old!.By : ""
                });
            }

            var list = includeExisting ? rows : rows.Where(r => !r.Exists).ToList();
            return new Plan
            {
                Day = day,
                ClassName = classes.TryGetValue("1", out var c1) ? c1.Name : "",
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
        AppConfig config, string day, IReadOnlyList<PlanRow> rows, bool overwrite, CancellationToken ct)
    {
        var cs = AttendanceService.ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs))
            return new ApplyResult { Error = "没配置考勤数据库连接。" };
        if (rows.Count == 0)
            return new ApplyResult { Error = "没有要写的行。" };

        var target = rows.Where(r => overwrite || !r.Exists).ToList();
        if (target.Count == 0)
            return new ApplyResult { Error = "这些人在台账里都已经有了，按设置没有覆盖。" };

        var backupDir = Path.Combine(AppContext.BaseDirectory, "Backups", "timer_list");
        Directory.CreateDirectory(backupDir);
        var backupFile = Path.Combine(backupDir, $"timer_list-{day}-{DateTime.Now:HHmmss}.json");

        var inserted = 0;
        var updated = 0;
        var failed = 0;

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
                }
                catch
                {
                    failed++;
                }
            }

            return new ApplyResult { Inserted = inserted, Updated = updated, Failed = failed, BackupFile = backupFile };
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

    private static async Task<int> UpsertAsync(
        SqlConnection conn, string day, string createDate, PlanRow r, bool overwrite, CancellationToken ct)
    {
        var sql = overwrite
            ? """
              update timer_list set
                 card_no=@card, class_id=@cls, dept_id=@dept, group_id=@grp, create_date=@cd, create_user_id='dm',
                 on_date=@ond, on_time_1=@on1, off_time_1=@off1, on_time_2=@on2, off_time_2=@off2,
                 total_minute=@total, on_late_minute=@late, off_early_minute=@early, absent_minute=@absent,
                 adjust_flag=0, overtime_minute=0, factor_overtime_minute=0
               where class_date=@d and emp_id=@emp;
              if @@rowcount = 0
                insert into timer_list
                   (emp_id, class_date, card_no, class_id, dept_id, group_id, create_date, create_user_id,
                    on_date, on_time_1, off_time_1, on_time_2, off_time_2,
                    total_minute, on_late_minute, off_early_minute, absent_minute,
                    adjust_flag, overtime_minute, factor_overtime_minute)
                values (@emp, @d, @card, @cls, @dept, @grp, @cd, 'dm',
                    @ond, @on1, @off1, @on2, @off2,
                    @total, @late, @early, @absent,
                    0, 0, 0);
              select 1;
              """
            : """
              insert into timer_list
                 (emp_id, class_date, card_no, class_id, dept_id, group_id, create_date, create_user_id,
                  on_date, on_time_1, off_time_1, on_time_2, off_time_2,
                  total_minute, on_late_minute, off_early_minute, absent_minute,
                  adjust_flag, overtime_minute, factor_overtime_minute)
              values (@emp, @d, @card, @cls, @dept, @grp, @cd, 'dm',
                  @ond, @on1, @off1, @on2, @off2,
                  @total, @late, @early, @absent,
                  0, 0, 0);
              select 1;
              """;

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@emp", r.EmpId);
        cmd.Parameters.AddWithValue("@d", day);
        cmd.Parameters.AddWithValue("@card", r.Card);
        cmd.Parameters.AddWithValue("@cls", r.ClassId);
        cmd.Parameters.AddWithValue("@dept", r.DeptId);
        cmd.Parameters.AddWithValue("@grp", r.GroupId);
        cmd.Parameters.AddWithValue("@cd", createDate);
        cmd.Parameters.AddWithValue("@ond", Hhmm(r.On1));
        cmd.Parameters.AddWithValue("@on1", r.On1);
        cmd.Parameters.AddWithValue("@off1", r.Off1);
        cmd.Parameters.AddWithValue("@on2", r.On2);
        cmd.Parameters.AddWithValue("@off2", r.Off2);
        cmd.Parameters.AddWithValue("@total", r.Total);
        cmd.Parameters.AddWithValue("@late", r.Late);
        cmd.Parameters.AddWithValue("@early", r.Early);
        cmd.Parameters.AddWithValue("@absent", r.Absent);
        var o = await cmd.ExecuteScalarAsync(ct);
        return o is null ? 0 : 1;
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

    private sealed class ClassDef
    {
        public string ClassId { get; init; } = "1";
        public string Name { get; init; } = "";
        public List<(int Beg, int End)> Segs { get; init; } = new();
    }

    private static async Task<Dictionary<string, ClassDef>> LoadClassesAsync(SqlConnection conn, CancellationToken ct)
    {
        var map = new Dictionary<string, ClassDef>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqlCommand("select * from timer_class_def", conn) { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = Str(r, "class_id");
            if (id == "") continue;
            var segs = new List<(int, int)>();
            for (var i = 1; i <= 5; i++)
            {
                var b = AttendanceService.ParseClock(Str(r, $"beg_time_{i}"), -1);
                var e = AttendanceService.ParseClock(Str(r, $"end_time_{i}"), -1);
                if (b >= 0 && e > b) segs.Add((b, e));
            }
            if (segs.Count == 0) continue;
            map[id] = new ClassDef { ClassId = id, Name = Str(r, "name"), Segs = segs };
        }
        if (!map.ContainsKey("1"))
            map["1"] = new ClassDef { ClassId = "1", Name = "默认(08:00-12:00,13:30-17:30)", Segs = new List<(int, int)> { (480, 720), (810, 1050) } };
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

    private static async Task<Dictionary<string, EmpRow>> LoadEmpsAsync(SqlConnection conn, CancellationToken ct)
    {
        var map = new Dictionary<string, EmpRow>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqlCommand(
            "select emp_id, isnull(name,''), isnull(emp_card_no,''), isnull(dept_id,''), isnull(cross_group_id,'') from emp",
            conn) { CommandTimeout = 120 };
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

    private sealed record CalcResult(string On1, string Off1, string On2, string Off2, int Total, int Late, int Early, int Absent);

    /// <summary>
    /// 按 HR 的口径折当天的打卡：打卡按时间顺序配对成「上班 / 下班」，
    /// 第 1、2 张给第一段，第 3、4 张给第二段……；每段分钟数封顶为该段时长；
    /// 一段里一张卡都没有记缺勤；只有上班卡没有下班卡记 0 分钟（人还没走，不算缺勤）。
    /// 只有一段的班次（如 08:00-17:30）直接取当天首末卡。
    /// </summary>
    private static CalcResult Calc(ClassDef def, List<int> times)
    {
        var on = new[] { "", "", "" };
        var off = new[] { "", "", "" };
        var total = 0;
        var absent = 0;
        var late = 0;
        var early = 0;

        if (def.Segs.Count == 1)
        {
            var (beg, end) = def.Segs[0];
            var len = end - beg;
            var ts = times.Where(t => t <= end + 30).ToList();
            if (ts.Count == 0)
            {
                absent += len;
            }
            else
            {
                on[0] = Fmt(ts[0]);
                if (ts.Count >= 2)
                {
                    off[0] = Fmt(ts[^1]);
                    total += Math.Min(ts[^1] - ts[0], len);
                }
            }
        }
        else
        {
            for (var i = 0; i < def.Segs.Count && i < 3; i++)
            {
                var (beg, end) = def.Segs[i];
                var len = end - beg;
                var onIdx = i * 2;
                var offIdx = onIdx + 1;

                if (times.Count <= onIdx || times[onIdx] > end + 30)
                {
                    absent += len;
                    continue;
                }

                on[i] = Fmt(times[onIdx]);
                if (times.Count <= offIdx || times[offIdx] > end + 30) continue;

                off[i] = Fmt(times[offIdx]);
                total += Math.Min(Math.Max(times[offIdx] - times[onIdx], 0), len);
            }
        }

        // 迟到：第一段的上班卡晚于第一段上班时间
        var firstPunch = times.Count > 0 ? times[0] : -1;
        if (firstPunch >= 0 && def.Segs.Count > 0 && firstPunch > def.Segs[0].Beg)
            late = Math.Min(firstPunch - def.Segs[0].Beg, 600);

        // 早退：当天最后一张卡早于最后一段下班时间
        var lastPunch = times.Count > 0 ? times[^1] : -1;
        var lastSeg = def.Segs.Count > 0 ? def.Segs[^1] : (Beg: 0, End: 0);
        if (lastPunch >= 0 && lastSeg.End > 0 && lastPunch < lastSeg.End && lastPunch >= lastSeg.Beg)
            early = Math.Min(lastSeg.End - lastPunch, 600);

        return new CalcResult(on[0], off[0], on[1], off[1], total, late, early, absent);
    }

    private static string Fmt(int minutes)
    {
        if (minutes < 0) return "";
        var h = minutes / 60;
        var m = minutes % 60;
        return $"{h:00}{m:00}00";
    }
}
