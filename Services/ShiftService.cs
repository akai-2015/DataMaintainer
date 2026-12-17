using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

/// <summary>
/// 班次：一天分几段、每段几点上班几点下班，以及「提前/延后多少分钟内的卡才算这张卡」的窗口。
///
/// 表结构跟旧系统一致，直接读写 HR 的 <c>timer_class_def</c>（旧客户端「考勤 → 考勤班次」里看到的同一批数据）：
///   beg_time_1..5 / end_time_1..5       每段的上下班时刻（HHmm，如 0800）
///   beg_before_1..5 / beg_after_1..5    上班卡的窗口：提前 / 延后多少分钟之内算这张卡
///   end_before_1..5 / end_after_1..5    下班卡的窗口
///
/// 为什么要窗口：以前按「第 1、2 张卡 = 第一段上下班，第 3、4 张 = 第二段」，中午在 12:00 连打 4 次卡，
/// 第 3、4 张就被当成第二段的上下班，工时和迟到早退全乱。按窗口归类之后，同一张卡只可能落在一段里，
/// 落在所有窗口之外的卡记为「无效卡」，不参与工时。
/// </summary>
public static class ShiftService
{
    /// <summary>最多支持到第几段（timer_list 有 on_time_1..5）。按打卡习惯只写到第 3 段（6 次卡）。</summary>
    public const int MaxSegs = 3;

    public sealed record Seg(int Beg, int End, int BegBefore, int BegAfter, int EndBefore, int EndAfter)
    {
        public int Len => Math.Max(0, End - Beg);
    }

    public sealed class ShiftDef
    {
        public string ClassId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Note { get; set; } = "";
        public bool Stopped { get; set; }
        public List<Seg> Segs { get; set; } = new();

        public int SegCount => Segs.Count;
        public int PlanMinutes => Segs.Sum(s => s.Len);

        /// <summary>08:00-12:00 / 13:30-17:30 / 18:00-21:00</summary>
        public string Brief => Segs.Count == 0
            ? "（没设时段）"
            : string.Join(" / ", Segs.Select(s => $"{Hm(s.Beg)}-{Hm(s.End)}"));

        public string SegCountText => SegCount == 0 ? "—" : $"{SegCount} 段 · {SegCount * 2} 次卡";
        public string StateText => Stopped ? "停用" : "启用";

        /// <summary>下拉里显示用：「1 职员」。</summary>
        public string Title => $"{ClassId} {Name}".Trim();

        public ShiftDef Clone() => new()
        {
            ClassId = ClassId,
            Name = Name,
            Note = Note,
            Stopped = Stopped,
            Segs = Segs.Select(s => s with { }).ToList()
        };

        public static string Hm(int minutes) =>
            minutes < 0 ? "—" : $"{minutes / 60:00}:{minutes % 60:00}";

        /// <summary>分钟数 → 旧系统写的 HHmm（0800）。24:00 写回 0000，夜里 25:00 写回 0100。</summary>
        public static string Hhmm4(int minutes) =>
            minutes < 0 ? "" : $"{minutes / 60 % 24:00}{minutes % 60:00}";
    }

    /// <summary>一天匹配出来的结果：每段的上下班时刻、有效/无效卡。</summary>
    public sealed class ShiftMatch
    {
        public List<(string On, string Off)> Segs { get; init; } = new();
        public int Total { get; init; }
        public int Late { get; init; }
        public int Early { get; init; }
        public int Absent { get; init; }
        public List<int> Used { get; init; } = new();
        public List<int> Unused { get; init; } = new();
        public int Punches { get; init; }
        public bool AnyOn => Segs.Any(s => s.On != "");

        /// <summary>1555,1202,1335 这种给人看的写法。</summary>
        public string UnusedText => Unused.Count == 0
            ? ""
            : string.Join(" ", Unused.Select(t => $"{t / 60:00}:{t % 60:00}"));
    }

    // ---------- 读 ----------

    public static async Task<List<ShiftDef>> LoadAsync(string cs, CancellationToken ct)
    {
        var list = new List<ShiftDef>();
        if (string.IsNullOrWhiteSpace(cs)) return list;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("select * from timer_class_def order by class_id", conn)
        { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = Str(r, "class_id").Trim();
            if (id == "") continue;

            var def = new ShiftDef
            {
                ClassId = id,
                Name = Str(r, "name").Trim(),
                Note = Str(r, "note_info").Trim(),
                Stopped = Str(r, "stop_flag").Trim().Equals("Y", StringComparison.OrdinalIgnoreCase)
            };

            for (var i = 1; i <= 5; i++)
            {
                var beg = AttendanceService.ParseClock(Str(r, $"beg_time_{i}"), -1);
                var end = AttendanceService.ParseClock(Str(r, $"end_time_{i}"), -1);
                if (beg < 0 || end < 0) continue;
                if (end == beg) continue;                       // 0000-0000 这种占位段，跳过

                // 跨零点的段：20:00-00:00（end=0）是夜里 24:00；20:00-02:00 这类 end<beg 的顺延到下一天。
                // 以前这里 end<=beg 直接 continue，夜班（33 夜班 2000-0000 / 0100-0800）第一段被整段丢掉，
                // 剩一段 01:00-08:00，00:55/08:09 就被配成「第一段上下班」，缺勤和失效卡全算错。
                if (end == 0 && beg > 0) end = 1440;
                else if (end < beg)
                {
                    if (beg < 12 * 60) continue;                // 上午开始却 end<beg，是填错的段（如 0800-0430），跳过
                    end += 1440;
                }

                def.Segs.Add(new Seg(beg, end,
                    Num(r, $"beg_before_{i}", 60), Num(r, $"beg_after_{i}", 60),
                    Num(r, $"end_before_{i}", 60), Num(r, $"end_after_{i}", 60)));
            }

            list.Add(def);
        }
        return list;
    }

    private static string Str(SqlDataReader r, string col)
    {
        try
        {
            var i = r.GetOrdinal(col);
            return r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i)) ?? "";
        }
        catch { return ""; }
    }

    private static int Num(SqlDataReader r, string col, int fallback)
    {
        try
        {
            var i = r.GetOrdinal(col);
            if (r.IsDBNull(i)) return fallback;
            return Convert.ToInt32(r.GetValue(i));
        }
        catch { return fallback; }
    }

    /// <summary>没有任何班次时的兜底：白班两段。</summary>
    public static ShiftDef Fallback() => new()
    {
        ClassId = "1",
        Name = "默认班次（08:00-12:00 / 13:30-17:30）",
        Segs = new List<Seg>
        {
            new(8 * 60, 12 * 60, 60, 60, 60, 60),
            new(13 * 60 + 30, 17 * 60 + 30, 60, 60, 60, 60)
        }
    };

    public static ShiftDef? Resolve(IEnumerable<ShiftDef> defs, string classId)
    {
        var list = defs.ToList();
        return list.FirstOrDefault(d => string.Equals(d.ClassId, classId, StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(d => d.ClassId == "1" && d.Segs.Count > 0)
               ?? (list.FirstOrDefault(d => d.Segs.Count > 0) ?? Fallback());
    }

    /// <summary>
    /// 旧系统里 class_id='#' 的班次叫「根据打卡记录自动匹配班次」：没排班的人用它。
    /// 这里拿当天打卡把每个班次都试一遍，选「用上的卡最多、浪费的卡最少」的那个。
    /// </summary>
    public static ShiftDef? AutoMatch(IEnumerable<ShiftDef> defs, IReadOnlyList<int> times)
    {
        if (times.Count == 0) return null;

        ShiftDef? best = null;
        var bestScore = int.MinValue;
        foreach (var d in defs.Where(d => d.Segs.Count > 0 && !d.Stopped))
        {
            var m = Match(d, times);
            var score = m.Used.Count * 100 - m.Unused.Count * 40 + m.Segs.Count(s => s.On != "") * 5;
            if (score > bestScore)
            {
                bestScore = score;
                best = d;
            }
        }
        return best;
    }

    // ---------- 判定 ----------

    /// <summary>
    /// 按窗口把打卡归到各段：每段的上班卡取窗口内最早一张、下班卡取窗口内最晚一张，
    /// 一张卡只用一次；落在所有窗口之外的卡是「无效卡」。
    /// </summary>
    public static ShiftMatch Match(ShiftDef def, IReadOnlyList<int> times, int grace = 0)
    {
        var origs = times.Distinct().OrderBy(x => x).ToList();

        // 跨零点的段（20:00-24:00 / 01:00-08:00）下班窗口会超过 24:00，
        // 所以凌晨的卡（00:01）还要按「24:01」再放一份进池子，才能落进 23:00-00:30 这种窗口；
        // 两个坐标指向同一张卡（Orig），用过的卡不会再用第二次。
        var pool = new List<(int Abs, int Orig)>();
        foreach (var t in origs)
        {
            pool.Add((t, t));
            if (t < 12 * 60) pool.Add((t + 1440, t));
        }
        pool.Sort((a, b) => a.Abs.CompareTo(b.Abs));

        var used = new List<int>();
        var segs = new List<(string, string)>();
        var total = 0;
        var absent = 0;
        var late = 0;
        var early = 0;

        foreach (var s in def.Segs.Take(MaxSegs))
        {
            var len = s.Len;
            int? on = null, off = null;

            var onLo = s.Beg - Math.Max(0, s.BegBefore);
            var onHi = s.Beg + Math.Max(0, s.BegAfter);
            foreach (var p in pool)
            {
                if (used.Contains(p.Orig)) continue;
                if (p.Abs < onLo) continue;
                if (p.Abs > onHi) break;
                on = p.Abs;
                used.Add(p.Orig);
                break;
            }

            var offLo = s.End - Math.Max(0, s.EndBefore);
            var offHi = s.End + Math.Max(0, s.EndAfter);
            for (var i = pool.Count - 1; i >= 0; i--)
            {
                var p = pool[i];
                if (used.Contains(p.Orig)) continue;
                if (p.Abs > offHi) continue;
                if (p.Abs < offLo) break;
                off = p.Abs;
                used.Add(p.Orig);
                break;
            }

            if (on is not null && on.Value > s.Beg + grace) late += Math.Min(on.Value - s.Beg, 600);
            if (off is not null && off.Value < s.End - grace) early += Math.Min(s.End - off.Value, 600);

            if (on is null && off is null)
                absent += len;                       // 整段一张卡都没有：整段缺勤
            else if (on is not null && off is not null)
                total += Math.Min(Math.Max(off.Value - on.Value, 0), len);
            // 只有下班卡（漏打上班卡）/ 只有上班卡（还没下班）：记「缺卡」，不算缺勤也不算工时，
            // 免得夜班 20:00-24:00 只打了 00:01 下班卡就被判 4 小时缺勤。

            segs.Add((on is null ? "" : Fmt(on.Value), off is null ? "" : Fmt(off.Value)));
        }

        var unused = origs.Where(t => !used.Contains(t)).ToList();
        return new ShiftMatch
        {
            Segs = segs,
            Total = total,
            Late = late,
            Early = early,
            Absent = absent,
            Used = used.OrderBy(x => x).ToList(),
            Unused = unused,
            Punches = origs.Count
        };
    }

    /// <summary>分钟数 → timer_list 的 HHmmss 写法。过 24:00 的按次日钟面写（24:01 → 000100）。</summary>
    public static string Fmt(int minutes) =>
        minutes < 0 ? "" : $"{minutes / 60 % 24:00}{minutes % 60:00}00";

    // ---------- 写 ----------

    /// <summary>保存一个班次（存在就更新，不存在就新增）。</summary>
    public static async Task<string> SaveAsync(string cs, ShiftDef def, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(def.ClassId)) return "班次编号不能为空。";
        if (def.Segs.Count == 0) return "至少要设一段上下班时间。";
        if (def.Segs.Count > MaxSegs) return $"最多支持 {MaxSegs} 段（{MaxSegs * 2} 次卡）。";

        for (var i = 0; i < def.Segs.Count; i++)
            if (def.Segs[i].End <= def.Segs[i].Beg)
                return $"第 {i + 1} 段的下班时间要比上班时间晚。";

        // 时段先后：夜班第二段（01:00-08:00）比第一段（20:00-00:00）的钟面数字小，
        // 所以先按天往上顺延再比前后，不能直接比 beg 的数字。
        var spans = new List<(int B, int E)>();
        var shift = 0;
        for (var i = 0; i < def.Segs.Count; i++)
        {
            var s = def.Segs[i];
            var b = s.Beg + shift;
            var e = s.End + shift;
            while (i > 0 && b < spans[i - 1].B) { shift += 1440; b += 1440; e += 1440; }
            if (i > 0 && b < spans[i - 1].E - 120)
                return $"第 {i} 段和第 {i + 1} 段重叠了 {spans[i - 1].E - b} 分钟，窗口会打架。";
            spans.Add((b, e));
        }

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        var sets = new List<string>();
        var prm = new List<SqlParameter>();
        for (var i = 1; i <= 5; i++)
        {
            var seg = i <= def.Segs.Count ? def.Segs[i - 1] : null;
            sets.Add($"beg_time_{i}=@b{i}, end_time_{i}=@e{i}, beg_before_{i}=@bb{i}, beg_after_{i}=@ba{i}, " +
                     $"end_before_{i}=@eb{i}, end_after_{i}=@ea{i}");
            prm.Add(new SqlParameter($"@b{i}", seg is null ? "" : ShiftDef.Hhmm4(seg.Beg)));
            prm.Add(new SqlParameter($"@e{i}", seg is null ? "" : ShiftDef.Hhmm4(seg.End)));
            prm.Add(new SqlParameter($"@bb{i}", (object?)seg?.BegBefore ?? DBNull.Value));
            prm.Add(new SqlParameter($"@ba{i}", (object?)seg?.BegAfter ?? DBNull.Value));
            prm.Add(new SqlParameter($"@eb{i}", (object?)seg?.EndBefore ?? DBNull.Value));
            prm.Add(new SqlParameter($"@ea{i}", (object?)seg?.EndAfter ?? DBNull.Value));
        }

        var sql = $"""
            if exists(select 1 from timer_class_def where class_id=@id)
            begin
              update timer_class_def set name=@nm, note_info=@nt, stop_flag=@st, {string.Join(", ", sets)}
               where class_id=@id;
              select 1;
            end
            else
            begin
              insert into timer_class_def(class_id, name, note_info, stop_flag, create_date, create_user_id,
                     beg_time_1, end_time_1, beg_before_1, beg_after_1, end_before_1, end_after_1,
                     beg_time_2, end_time_2, beg_before_2, beg_after_2, end_before_2, end_after_2,
                     beg_time_3, end_time_3, beg_before_3, beg_after_3, end_before_3, end_after_3,
                     beg_time_4, end_time_4, beg_time_5, end_time_5)
              values(@id, @nm, @nt, @st, @cd, 'dm',
                     @b1, @e1, @bb1, @ba1, @eb1, @ea1,
                     @b2, @e2, @bb2, @ba2, @eb2, @ea2,
                     @b3, @e3, @bb3, @ba3, @eb3, @ea3,
                     @b4, @e4, @b5, @e5);
              select 2;
            end
            """;

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@id", def.ClassId.Trim());
        cmd.Parameters.AddWithValue("@nm", def.Name.Trim());
        cmd.Parameters.AddWithValue("@nt", def.Note ?? "");
        cmd.Parameters.AddWithValue("@st", def.Stopped ? "Y" : "N");
        cmd.Parameters.AddWithValue("@cd", DateTime.Today.ToString("yyyyMMdd"));
        foreach (var p in prm) cmd.Parameters.Add(p);

        await cmd.ExecuteScalarAsync(ct);
        return "";
    }

    public static async Task<int> SetStoppedAsync(string cs, string classId, bool stopped, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "update timer_class_def set stop_flag=@s where class_id=@id", conn) { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@s", stopped ? "Y" : "N");
        cmd.Parameters.AddWithValue("@id", classId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------- 排班（谁哪天用哪个班次） ----------

    /// <summary>把某部门在区间内的排班改成这个班次（timer_class_emp，跟旧系统同一张表）。</summary>
    public static async Task<int> AssignDeptAsync(
        string cs, string fromDay, string toDay, string deptId, string classId, CancellationToken ct)
    {
        const string sql = """
            declare @emps table(emp_id nvarchar(32) primary key);
            insert into @emps(emp_id)
            select emp_id from emp where isnull(state,'') <> 'F' and dept_id = @dept;

            delete from timer_class_emp
             where class_date between @f and @t
               and emp_id in (select emp_id from @emps);

            declare @d char(8) = @f;
            while @d <= @t
            begin
              insert into timer_class_emp(class_date, class_id, emp_id)
              select @d, @cls, emp_id from @emps;
              set @d = convert(char(8), dateadd(day, 1, convert(date, @d)), 112);
            end
            select @@rowcount;
            """;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.AddWithValue("@dept", deptId);
        cmd.Parameters.AddWithValue("@f", fromDay);
        cmd.Parameters.AddWithValue("@t", toDay);
        cmd.Parameters.AddWithValue("@cls", classId);
        await cmd.ExecuteNonQueryAsync(ct);

        await using var cnt = new SqlCommand(
            "select count(*) from timer_class_emp where class_date between @f and @t and class_id=@cls", conn);
        cnt.Parameters.AddWithValue("@f", fromDay);
        cnt.Parameters.AddWithValue("@t", toDay);
        cnt.Parameters.AddWithValue("@cls", classId);
        return Convert.ToInt32(await cnt.ExecuteScalarAsync(ct));
    }

    /// <summary>
    /// 某天该人的班次：个人排班 → 辅助分组的默认班次 → 自动匹配 → 默认 1 职员。
    /// 组默认班次只要跟当天打卡对得上（至少有一张卡落进它的窗口）就用它，
    /// 完全对不上（例如职员临时被拉去上夜班）才去自动匹配，免得把白班的人按夜班算。
    /// </summary>
    public static ShiftDef ResolveFor(string classIdFromAssign, string groupDefault,
        IEnumerable<ShiftDef> defs, IReadOnlyList<int> times, int grace = 0)
    {
        var list = defs.ToList();
        if (!string.IsNullOrWhiteSpace(classIdFromAssign) && classIdFromAssign != "#")
            return Resolve(list, classIdFromAssign);

        if (!string.IsNullOrWhiteSpace(groupDefault))
        {
            var g = Resolve(list, groupDefault);
            if (g.ClassId == groupDefault.Trim() &&
                (times.Count == 0 || Match(g, times, grace).Used.Count > 0))
                return g;
        }

        var auto = AutoMatch(list.Where(d => d.ClassId != "#"), times);
        return auto ?? Resolve(list, "1");
    }
}
