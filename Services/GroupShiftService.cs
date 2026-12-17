using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

/// <summary>
/// 辅助分组 → 默认班次。
///
/// HR 的「辅助分组」是两倍的表：<c>timer_emp_group</c>（组：A 职员 / B 员工 / C 清洁工 / D 保安 /
/// E 夜班 / F 派遣工 / G 临时工 / H 外勤业务 / I 电子车间 / J TikTok）和
/// <c>timer_emp_group_map</c>（谁在哪组）。旧系统里分组只用来堆报表，不管排班。
///
/// 这里补一层「组 → 默认班次 + 一周哪几天上班」，存在本工具自己的表 <c>dm_group_shift</c> 里：
///   职员（A）默认白班 <c>1 职员</c>，周一到周五；
///   员工（B）默认 <c>2 员工</c>，周一到周六（周六算正班天数，工时按周末口径算钱）；
///   夜班（E）默认 <c>33 夜班</c>，保安（D）默认 <c>889 保安门岗</c>，这些人每天都排。
/// 这样自动处理时：有个人排班就用个人的，没有就按组默认，组默认也没配才去自动匹配打卡。
/// 职员因此不会被自动挑到夜班；个别人确实上夜班，用「套用到该人」单独指定即可。
/// </summary>
public static class GroupShiftService
{
    /// <summary>一个分组 + 它的默认班次与工作日。</summary>
    public sealed class Rule
    {
        public string GroupId { get; init; } = "";
        public string Name { get; init; } = "";
        public int Count { get; set; }
        public string ClassId { get; set; } = "";
        public string ClassName { get; set; } = "";
        public string WorkDays { get; set; } = "1234567";

        public string ClassText => ClassId == "" ? "（没配，按打卡自动匹配）" : $"{ClassId} {ClassName}".Trim();
        public string DaysText => DaysTextOf(WorkDays);
        public string GroupText => $"{GroupId} {Name}".Trim();
        /// <summary>下拉里显示用：「A 职员（67 人）」。</summary>
        public string PickerText => $"{GroupText}（{Count:N0} 人）";
    }

    /// <summary>「12345」→「周一~周五」；「123456」→「周一~周六」；「1234567」→「每天」。</summary>
    public static string DaysTextOf(string mask)
    {
        var set = new HashSet<char>((mask ?? "").Where(c => c >= '1' && c <= '7'));
        if (set.Count == 0) return "每天";
        if (set.Count == 7) return "每天";
        var order = "1234567";
        var idx = order.Where(set.Contains).Select(c => c - '0').ToList();
        var contiguous = idx.Count == idx[^1] - idx[0] + 1;
        string[] names = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
        if (contiguous && idx.Count >= 2) return $"{names[idx[0] - 1]}~{names[idx[^1] - 1]}";
        return string.Join("、", idx.Select(i => names[i - 1]));
    }

    /// <summary>这天该不该上班（1=周一 … 7=周日）。</summary>
    public static bool IsWorkDay(string mask, DateTime day)
    {
        if (string.IsNullOrWhiteSpace(mask)) return true;
        var c = (char)('0' + (int)(day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek));
        return mask.IndexOf(c) >= 0;
    }

    private const string Ddl = """
        if object_id('dm_group_shift') is null
        begin
          create table dm_group_shift(
            group_id     nvarchar(8)  not null primary key,
            class_id     nvarchar(16) not null default '',
            work_days    nvarchar(7)  not null default '1234567',
            update_date  char(8)      not null default '',
            update_user_id nvarchar(20) not null default 'dm');
        end
        """;

    /// <summary>第一次用就按现在的分组把默认值种进去（种完就能在界面上改）。</summary>
    private const string Seed = """
        if not exists(select 1 from dm_group_shift)
        begin
          insert into dm_group_shift(group_id, class_id, work_days, update_date, update_user_id)
          select g.group_id,
                 case g.group_id when 'A' then '1' when 'B' then '2' when 'C' then '1'
                                 when 'D' then '889' when 'E' then '33' when 'F' then '6'
                                 when 'G' then '45' when 'H' then '1111' when 'I' then '1112'
                                 when 'J' then '1114' else '' end,
                 case g.group_id when 'D' then '1234567' when 'E' then '1234567'
                                 else '12345' end,
                 convert(char(8), getdate(), 112), 'dm'
            from timer_emp_group g;
        end
        """;

    public static async Task EnsureAsync(string cs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cs)) return;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(Ddl + "\n" + Seed, conn) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>所有分组 + 在职人数 + 默认班次，班次名一起带出来。</summary>
    public static async Task<List<Rule>> LoadAsync(string cs, CancellationToken ct)
    {
        var list = new List<Rule>();
        if (string.IsNullOrWhiteSpace(cs)) return list;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using (var cmd = new SqlCommand(Ddl + "\n" + Seed, conn) { CommandTimeout = 60 })
            await cmd.ExecuteNonQueryAsync(ct);

        const string sql = """
            select g.group_id, isnull(g.group_name,''),
                   (select count(*) from timer_emp_group_map m join emp e on e.emp_id = m.emp_id
                     where m.group_id = g.group_id and isnull(e.state,'') <> 'F') c,
                   isnull(s.class_id,''), isnull(s.work_days,''),
                   isnull(cd.name,'')
              from timer_emp_group g
              left join dm_group_shift s on s.group_id = g.group_id
              left join timer_class_def cd on cd.class_id = s.class_id
             order by g.group_id
            """;
        await using var r = await new SqlCommand(sql, conn) { CommandTimeout = 60 }.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new Rule
            {
                GroupId = r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                Name = r.IsDBNull(1) ? "" : r.GetString(1).Trim(),
                Count = r.IsDBNull(2) ? 0 : Convert.ToInt32(r.GetValue(2)),
                ClassId = r.IsDBNull(3) ? "" : r.GetString(3).Trim(),
                WorkDays = r.IsDBNull(4) || r.GetString(4).Trim() == "" ? "1234567" : r.GetString(4).Trim(),
                ClassName = r.IsDBNull(5) ? "" : r.GetString(5).Trim()
            });
        }
        return list;
    }

    /// <summary>自动处理用：分组 → 规则（表不存在就先建+种默认值）。</summary>
    public static async Task<Dictionary<string, Rule>> RulesAsync(string cs, CancellationToken ct)
    {
        var map = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in await LoadAsync(cs, ct)) map[r.GroupId] = r;
        return map;
    }

    /// <summary>某人属于哪个辅助分组（在职人员）。</summary>
    public static async Task<Dictionary<string, string>> MapAsync(
        SqlConnection conn, CancellationToken ct, string cs = "")
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var own = false;
        if (conn.State != System.Data.ConnectionState.Open)
        {
            if (string.IsNullOrWhiteSpace(cs)) return map;
            conn = new SqlConnection(cs);
            await conn.OpenAsync(ct);
            own = true;
        }
        try
        {
            await using var cmd = new SqlCommand("select emp_id, group_id from timer_emp_group_map", conn)
            { CommandTimeout = 60 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var e = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
                var g = r.IsDBNull(1) ? "" : r.GetString(1).Trim();
                if (e != "" && g != "") map[e] = g;
            }
        }
        finally
        {
            if (own) await conn.DisposeAsync();
        }
        return map;
    }

    public static async Task<string> SaveRuleAsync(string cs, string groupId, string classId,
        string workDays, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return "先选分组。";
        workDays = new string((workDays ?? "").Where(c => c >= '1' && c <= '7').Distinct().OrderBy(c => c).ToArray());
        if (workDays == "") workDays = "1234567";

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using (var cmd = new SqlCommand(Ddl, conn) { CommandTimeout = 60 })
            await cmd.ExecuteNonQueryAsync(ct);
        const string sql = """
            if exists(select 1 from dm_group_shift where group_id=@g)
              update dm_group_shift set class_id=@c, work_days=@w,
                     update_date=convert(char(8), getdate(), 112), update_user_id='dm'
               where group_id=@g;
            else
              insert into dm_group_shift(group_id, class_id, work_days, update_date, update_user_id)
              values(@g, @c, @w, convert(char(8), getdate(), 112), 'dm');
            """;
        await using var c2 = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        c2.Parameters.AddWithValue("@g", groupId);
        c2.Parameters.AddWithValue("@c", classId ?? "");
        c2.Parameters.AddWithValue("@w", workDays);
        await c2.ExecuteNonQueryAsync(ct);
        return "";
    }

    // ---------- 排班 ----------

    private const string GroupEmps = """
        select m.emp_id from timer_emp_group_map m join emp e on e.emp_id = m.emp_id
         where m.group_id = @g and isnull(e.state,'') <> 'F'
        """;

    /// <summary>
    /// 按分组套排班：只写该组工作日（周一~周六 / 每天 …）的那些天，
    /// 非工作日不动（周日原来排了夜班的不会被打乱）。
    /// </summary>
    public static async Task<int> AssignGroupAsync(string cs, DateTime from, DateTime to,
        string groupId, string classId, string workDays, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(classId)) return 0;
        if (from > to) (from, to) = (to, from);

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        var emps = new List<string>();
        await using (var q = new SqlCommand(GroupEmps, conn) { CommandTimeout = 60 })
        {
            q.Parameters.AddWithValue("@g", groupId);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) emps.Add(r.GetString(0).Trim());
        }
        if (emps.Count == 0) return 0;

        var wrote = 0;
        for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
        {
            if (!IsWorkDay(workDays, d)) continue;
            var day = d.ToString("yyyyMMdd");
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            try
            {
                await using (var del = new SqlCommand(
                    "delete from timer_class_emp where class_date=@d and emp_id=@e", conn, tx))
                {
                    del.Parameters.AddWithValue("@d", day);
                    var p = del.Parameters.Add("@e", System.Data.SqlDbType.NVarChar, 32);
                    foreach (var e in emps) { p.Value = e; await del.ExecuteNonQueryAsync(ct); }
                }
                await using (var ins = new SqlCommand(
                    "insert into timer_class_emp(class_date, class_id, emp_id) values(@d, @c, @e)", conn, tx))
                {
                    ins.Parameters.AddWithValue("@d", day);
                    ins.Parameters.AddWithValue("@c", classId);
                    var p = ins.Parameters.Add("@e", System.Data.SqlDbType.NVarChar, 32);
                    foreach (var e in emps) { p.Value = e; await ins.ExecuteNonQueryAsync(ct); }
                }
                await tx.CommitAsync(ct);
                wrote += emps.Count;
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }
        }
        return wrote;
    }

    /// <summary>给单个人套班次（特殊人员：职员里上夜班的那种）。</summary>
    public static async Task<int> AssignEmpAsync(string cs, DateTime from, DateTime to,
        string empId, string classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(empId) || string.IsNullOrWhiteSpace(classId)) return 0;
        if (from > to) (from, to) = (to, from);

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        var n = 0;
        for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
        {
            var day = d.ToString("yyyyMMdd");
            await using (var del = new SqlCommand(
                "delete from timer_class_emp where class_date=@d and emp_id=@e", conn) { CommandTimeout = 30 })
            {
                del.Parameters.AddWithValue("@d", day);
                del.Parameters.AddWithValue("@e", empId.Trim());
                await del.ExecuteNonQueryAsync(ct);
            }
            await using var ins = new SqlCommand(
                "insert into timer_class_emp(class_date, class_id, emp_id) values(@d, @c, @e)", conn)
            { CommandTimeout = 30 };
            ins.Parameters.AddWithValue("@d", day);
            ins.Parameters.AddWithValue("@c", classId);
            ins.Parameters.AddWithValue("@e", empId.Trim());
            n += await ins.ExecuteNonQueryAsync(ct);
        }
        return n;
    }
}
