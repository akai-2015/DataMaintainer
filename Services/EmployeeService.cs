using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

/// <summary>
/// 人员信息（只读）：给「/emp 人员信息」网页用，直接读老 HR 的 emp / emp_dept / 辅助分组表，
/// 一个字都不往 HR 库里写。口径跟加班单、日账保持一致：
///   state  A 试用期 / B 合同期 / D 兼职 / F 已离职（老 HR 字典 emp_state，F 才是离职）；
///   在职 = state &lt;&gt; 'F'；
///   入职看 hire_date、离职看 leave_date，都是 yyyyMMdd 文本，按前 6 位当月。
/// </summary>
public static class EmployeeService
{
    /// <summary>在职判定（老 HR 口径，跟加班单选人完全一致）。</summary>
    public const string ActiveWhere = "isnull(e.state,'') <> 'F'";

    public sealed class Emp
    {
        public string EmpId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Sex { get; init; } = "";
        public string DeptId { get; init; } = "";
        public string DeptName { get; init; } = "";
        public string GroupId { get; init; } = "";
        public string GroupName { get; init; } = "";
        public string State { get; init; } = "";
        public string HireDate { get; init; } = "";
        public string LeaveDate { get; init; } = "";
        public string Mobile { get; init; } = "";
        public string Card { get; init; } = "";
        public string Post { get; init; } = "";
        public string EmployType { get; init; } = "";

        public bool Active => State != "F";
        public string SexText => Sex switch { "A" => "男", "B" => "女", _ => "" };
        public string StateText => State switch
        {
            "A" => "试用期",
            "B" => "合同期",
            "D" => "兼职",
            "F" => "已离职",
            "" => "未填",
            _ => State
        };
        public string HireText => DateText(HireDate);
        public string LeaveText => DateText(LeaveDate);

        /// <summary>工龄：在职算到今天，离职算到离职日。</summary>
        public string YearsText
        {
            get
            {
                if (!TryDay(HireDate, out var from)) return "";
                var to = Active ? DateTime.Today : (TryDay(LeaveDate, out var lv) ? lv : DateTime.Today);
                if (to < from) return "";
                var months = (to.Year - from.Year) * 12 + to.Month - from.Month;
                if (to.Day < from.Day) months--;
                if (months < 0) months = 0;
                var y = months / 12;
                var m = months % 12;
                if (y == 0) return $"{m} 个月";
                return m == 0 ? $"{y} 年" : $"{y} 年 {m} 个月";
            }
        }
    }

    public sealed class Stat
    {
        public int Total { get; set; }          // 全表
        public int Active { get; set; }         // 在职
        public int Probation { get; set; }      // 试用期
        public int Contract { get; set; }       // 合同期
        public int PartTime { get; set; }       // 兼职
        public int LeftTotal { get; set; }      // 累计离职
        public int HireMonth { get; set; }      // 本月入职
        public int LeaveMonth { get; set; }     // 本月离职
        public int HirePrev { get; set; }       // 上月入职（对比用）
        public int LeavePrev { get; set; }      // 上月离职
        public int Net { get; set; }            // 本月净增 = 入职 - 离职
        public string Month { get; set; } = ""; // yyyyMM
        public List<(string DeptName, int Count)> ByDept { get; } = new();
        public List<(string GroupName, int Count)> ByGroup { get; } = new();
        public List<(string Month, int Hire, int Leave)> Trend { get; } = new();
    }

    public static async Task<Stat> StatsAsync(string cs, string? month, string? deptId, CancellationToken ct)
    {
        var m = NormalizeMonth(month);
        var prev = PrevMonth(m);
        var st = new Stat { Month = m };

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        var deptFilter = string.IsNullOrWhiteSpace(deptId) ? "" : " and isnull(e.dept_id,'') = @d ";

        // 状态分布 + 本月/上月入离职，一次扫完
        var sql =
            "select isnull(e.state,'') st, count(*) c, " +
            " sum(case when left(isnull(e.hire_date,''),6) = @m then 1 else 0 end) hire, " +
            " sum(case when left(isnull(e.leave_date,''),6) = @m then 1 else 0 end) lv, " +
            " sum(case when left(isnull(e.hire_date,''),6) = @p then 1 else 0 end) hire0, " +
            " sum(case when left(isnull(e.leave_date,''),6) = @p then 1 else 0 end) lv0 " +
            "from emp e where 1=1" + deptFilter + " group by isnull(e.state,'')";
        await using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 })
        {
            cmd.Parameters.AddWithValue("@m", m);
            cmd.Parameters.AddWithValue("@p", prev);
            if (!string.IsNullOrWhiteSpace(deptId)) cmd.Parameters.AddWithValue("@d", deptId.Trim());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var state = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
                var c = r.IsDBNull(1) ? 0 : r.GetInt32(1);
                var hire = r.IsDBNull(2) ? 0 : r.GetInt32(2);
                var leave = r.IsDBNull(3) ? 0 : r.GetInt32(3);
                var hire0 = r.IsDBNull(4) ? 0 : r.GetInt32(4);
                var leave0 = r.IsDBNull(5) ? 0 : r.GetInt32(5);
                st.Total += c;
                st.HireMonth += hire;
                st.LeaveMonth += leave;
                st.HirePrev += hire0;
                st.LeavePrev += leave0;
                switch (state)
                {
                    case "F": st.LeftTotal += c; break;
                    case "A": st.Probation += c; st.Active += c; break;
                    case "B": st.Contract += c; st.Active += c; break;
                    case "D": st.PartTime += c; st.Active += c; break;
                    default:
                        // 空/未知状态里也可能有没填状态的在职老员工
                        if (state != "F") st.Active += c;
                        break;
                }
            }
        }
        st.Net = st.HireMonth - st.LeaveMonth;

        // 在职人数的部门分布（只取前 10 个部门，剩下并成「其他」）
        var deptSql =
            "select top 10 isnull(d.dept_name, isnull(e.dept_id,'未定')) nm, count(*) c " +
            "from emp e left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d " +
            "on d.dept_id = e.dept_id where " + ActiveWhere + " group by isnull(d.dept_name, isnull(e.dept_id,'未定')) " +
            "order by count(*) desc";
        await using (var cmd = new SqlCommand(deptSql, conn) { CommandTimeout = 60 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                st.ByDept.Add((r.IsDBNull(0) ? "" : r.GetString(0), r.IsDBNull(1) ? 0 : r.GetInt32(1)));
        }

        // 在职人数的辅助分组分布（职员 / 员工 / 派遣工…）
        var groupSql =
            "select isnull(g.group_name,'未分组') nm, count(*) c from emp e " +
            "left join timer_emp_group_map m on m.emp_id = e.emp_id " +
            "left join timer_emp_group g on g.group_id = m.group_id " +
            "where " + ActiveWhere + deptFilter + " group by isnull(g.group_name,'未分组') order by count(*) desc";
        await using (var cmd = new SqlCommand(groupSql, conn) { CommandTimeout = 60 })
        {
            if (!string.IsNullOrWhiteSpace(deptId)) cmd.Parameters.AddWithValue("@d", deptId.Trim());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                st.ByGroup.Add((r.IsDBNull(0) ? "" : r.GetString(0), r.IsDBNull(1) ? 0 : r.GetInt32(1)));
        }

        // 近 6 个月入离职趋势
        var trendSql =
            "select left(isnull(hire_date,''),6) m, count(*) c from emp " +
            "where left(isnull(hire_date,''),6) between @from and @to group by left(isnull(hire_date,''),6)";
        var leaveSql =
            "select left(isnull(leave_date,''),6) m, count(*) c from emp " +
            "where left(isnull(leave_date,''),6) between @from and @to group by left(isnull(leave_date,''),6)";
        var months = new List<string>();
        var cursor = DateTime.ParseExact(m + "01", "yyyyMMdd", null);
        for (var i = 5; i >= 0; i--) months.Add(cursor.AddMonths(-i).ToString("yyyyMM"));
        var hireMap = new Dictionary<string, int>();
        var leaveMap = new Dictionary<string, int>();
        await using (var cmd = new SqlCommand(trendSql, conn) { CommandTimeout = 60 })
        {
            cmd.Parameters.AddWithValue("@from", months[0]);
            cmd.Parameters.AddWithValue("@to", months[^1]);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (!r.IsDBNull(0)) hireMap[r.GetString(0)] = r.IsDBNull(1) ? 0 : r.GetInt32(1);
        }
        await using (var cmd = new SqlCommand(leaveSql, conn) { CommandTimeout = 60 })
        {
            cmd.Parameters.AddWithValue("@from", months[0]);
            cmd.Parameters.AddWithValue("@to", months[^1]);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (!r.IsDBNull(0)) leaveMap[r.GetString(0)] = r.IsDBNull(1) ? 0 : r.GetInt32(1);
        }
        foreach (var mm in months)
            st.Trend.Add((mm, hireMap.GetValueOrDefault(mm), leaveMap.GetValueOrDefault(mm)));

        return st;
    }

    /// <summary>
    /// 人员明细。tab：active 在职 / hire 入职 / leave 离职 / left 已离职 / all 全部。
    /// 入职、离职两个页签默认按当月算，传了 from/to 就按传的区间。
    /// </summary>
    public static async Task<(List<Emp> Rows, int Total)> RowsAsync(
        string cs, string tab, string? deptId, string? groupId, string? keyword,
        string? fromDay, string? toDay, string? month, int page, int size, CancellationToken ct)
    {
        page = Math.Max(1, page);
        size = Math.Clamp(size, 10, 200);
        var m = NormalizeMonth(month);
        var tabKey = (tab ?? "").Trim().ToLowerInvariant();

        var where = new List<string>();
        var args = new Dictionary<string, object>();

        switch (tabKey)
        {
            case "hire":
                where.Add("left(isnull(e.hire_date,''),8) between @d1 and @d2");
                args["@d1"] = RangeFrom(fromDay, m);
                args["@d2"] = RangeTo(toDay, m);
                break;
            case "leave":
                where.Add("left(isnull(e.leave_date,''),8) between @d1 and @d2");
                args["@d1"] = RangeFrom(fromDay, m);
                args["@d2"] = RangeTo(toDay, m);
                break;
            case "left":
                where.Add("isnull(e.state,'') = 'F'");
                break;
            case "all":
                break;
            default: // active
                where.Add(ActiveWhere);
                break;
        }

        if (!string.IsNullOrWhiteSpace(deptId))
        {
            where.Add("isnull(e.dept_id,'') = @d");
            args["@d"] = deptId.Trim();
        }
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            where.Add("isnull(m.group_id,'') = @g");
            args["@g"] = groupId.Trim();
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            where.Add("(e.emp_id like @kw or e.name like @kw or isnull(e.mobile,'') like @kw or isnull(e.emp_card_no,'') like @kw)");
            args["@kw"] = "%" + keyword.Trim() + "%";
        }

        var whereSql = where.Count == 0 ? " where 1=1 " : " where " + string.Join(" and ", where) + " ";

        var from = "from emp e " +
                   "left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d on d.dept_id = e.dept_id " +
                   "left join timer_emp_group_map m on m.emp_id = e.emp_id " +
                   "left join timer_emp_group g on g.group_id = m.group_id ";

        var order = tabKey switch
        {
            "hire" => " order by isnull(e.hire_date,'') desc, e.emp_id ",
            "leave" => " order by isnull(e.leave_date,'') desc, e.emp_id ",
            "left" => " order by isnull(e.leave_date,'') desc, e.emp_id ",
            _ => " order by isnull(d.dept_name, isnull(e.dept_id,'')), e.emp_id "
        };

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        int total;
        await using (var cmd = new SqlCommand("select count(*) " + from + whereSql, conn) { CommandTimeout = 60 })
        {
            foreach (var kv in args) cmd.Parameters.AddWithValue(kv.Key, kv.Value);
            total = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
        }

        var rows = new List<Emp>();
        var sql = "select e.emp_id, isnull(e.name,''), isnull(e.sex,''), isnull(e.dept_id,''), " +
                  "isnull(d.dept_name, isnull(e.dept_id,'')), isnull(m.group_id,''), isnull(g.group_name,''), " +
                  "isnull(e.state,''), isnull(e.hire_date,''), isnull(e.leave_date,''), " +
                  "isnull(e.mobile,''), isnull(e.emp_card_no,''), isnull(e.dept_post,''), isnull(e.employ_type,'') " +
                  from + whereSql + order +
                  $" offset {(page - 1) * size} rows fetch next {size} rows only";
        await using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 })
        {
            foreach (var kv in args) cmd.Parameters.AddWithValue(kv.Key, kv.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows.Add(new Emp
                {
                    EmpId = r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                    Name = r.IsDBNull(1) ? "" : r.GetString(1),
                    Sex = r.IsDBNull(2) ? "" : r.GetString(2).Trim(),
                    DeptId = r.IsDBNull(3) ? "" : r.GetString(3).Trim(),
                    DeptName = r.IsDBNull(4) ? "" : r.GetString(4),
                    GroupId = r.IsDBNull(5) ? "" : r.GetString(5).Trim(),
                    GroupName = r.IsDBNull(6) ? "" : r.GetString(6),
                    State = r.IsDBNull(7) ? "" : r.GetString(7).Trim(),
                    HireDate = r.IsDBNull(8) ? "" : r.GetString(8).Trim(),
                    LeaveDate = r.IsDBNull(9) ? "" : r.GetString(9).Trim(),
                    Mobile = r.IsDBNull(10) ? "" : r.GetString(10),
                    Card = r.IsDBNull(11) ? "" : r.GetString(11),
                    Post = r.IsDBNull(12) ? "" : r.GetString(12),
                    EmployType = r.IsDBNull(13) ? "" : r.GetString(13).Trim()
                });
        }
        return (rows, total);
    }

    /// <summary>按当前筛选导 CSV（不分页，最多 5000 行防手滑）。</summary>
    public static async Task<string> ExportCsvAsync(
        string cs, string tab, string? deptId, string? groupId, string? keyword,
        string? fromDay, string? toDay, string? month, CancellationToken ct)
    {
        var (rows, total) = await RowsAsync(cs, tab, deptId, groupId, keyword, fromDay, toDay, month, 1, 200, ct);
        var all = rows;
        if (total > 200)
        {
            // 分页抓完，最多 5000 行
            all = new List<Emp>();
            for (var p = 1; p <= Math.Min(25, (int)Math.Ceiling(total / 200.0)); p++)
            {
                var (part, _) = await RowsAsync(cs, tab, deptId, groupId, keyword, fromDay, toDay, month, p, 200, ct);
                all.AddRange(part);
                if (part.Count < 200) break;
            }
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("工号,姓名,性别,部门,辅助分组,状态,入职日期,离职日期,工龄,手机,卡号,职务");
        foreach (var e in all)
            sb.AppendLine(string.Join(",",
                Q(e.EmpId), Q(e.Name), Q(e.SexText), Q(e.DeptName), Q(e.GroupName), Q(e.StateText),
                Q(e.HireText), Q(e.LeaveText), Q(e.YearsText), Q(e.Mobile), Q(e.Card), Q(e.Post)));
        return sb.ToString();
    }

    private static string Q(string s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n')
            ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    public static string NormalizeMonth(string? month)
    {
        var m = (month ?? "").Trim().Replace("-", "").Replace("/", "");
        if (m.Length >= 6 && int.TryParse(m[..6], out _)) return m[..6];
        return DateTime.Today.ToString("yyyyMM");
    }

    public static string PrevMonth(string m)
    {
        if (m.Length != 6 || !int.TryParse(m, out _)) return m;
        return DateTime.ParseExact(m + "01", "yyyyMMdd", null).AddMonths(-1).ToString("yyyyMM");
    }

    private static string RangeFrom(string? fromDay, string month)
    {
        var d = NormalizeDay(fromDay);
        return string.IsNullOrEmpty(d) ? month + "01" : d;
    }

    private static string RangeTo(string? toDay, string month)
    {
        var d = NormalizeDay(toDay);
        if (!string.IsNullOrEmpty(d)) return d;
        var start = DateTime.ParseExact(month + "01", "yyyyMMdd", null);
        return start.AddMonths(1).AddDays(-1).ToString("yyyyMMdd");
    }

    public static string NormalizeDay(string? s)
    {
        var t = (s ?? "").Trim().Replace("-", "").Replace("/", "");
        if (t.Length == 8 && int.TryParse(t, out _)) return t;
        return "";
    }

    private static bool TryDay(string s, out DateTime day)
    {
        day = default;
        var t = (s ?? "").Trim();
        return t.Length == 8 && DateTime.TryParseExact(t, "yyyyMMdd", null,
            System.Globalization.DateTimeStyles.None, out day);
    }

    private static string DateText(string s) =>
        TryDay(s, out var d) ? d.ToString("yyyy-MM-dd") : (s ?? "").Trim();
}
