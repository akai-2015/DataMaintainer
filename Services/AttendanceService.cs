using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DataMaintainer.Models;
using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

/// <summary>
/// 考勤与采集：中控考勤机（TCP 4370）探活 + 打卡正本（timer_original_rec）读取。
/// 打卡由人力资源系统的 tmzkems2 驱动从设备采集，本工具只做探活、核对与查询，不重复搬运，避免两份数据打架。
/// </summary>
public static class AttendanceService
{
    public sealed class ProbeRow
    {
        public string Ip { get; init; } = "";
        public string Name { get; init; } = "";
        public string SourceId { get; init; } = "";
        public string Location { get; init; } = "";
        public bool Online { get; init; }
        public long Ms { get; init; }
        public string Error { get; init; } = "";
    }

    public sealed class PunchRow
    {
        public string EmpId { get; init; } = "";
        public string Card { get; init; } = "";
        public string Name { get; init; } = "";
        public string Dept { get; init; } = "";
        /// <summary>20261216</summary>
        public string MarkDate { get; init; } = "";
        /// <summary>074400</summary>
        public string MarkTime { get; init; } = "";
        public string SourceId { get; init; } = "";
        public string Ip { get; init; } = "";

        public string Clock => MarkTime.Length >= 4 ? $"{MarkTime[..2]}:{MarkTime.Substring(2, 2)}" : MarkTime;
        public string Day => MarkDate.Length == 8 ? $"{MarkDate[..4]}-{MarkDate.Substring(4, 2)}-{MarkDate.Substring(6, 2)}" : MarkDate;
    }

    public sealed class RunRow
    {
        public string At { get; set; } = "";
        public string Kind { get; set; } = "";
        public int Total { get; set; }
        public int Online { get; set; }
        public int Rows { get; set; }
        public bool Ok { get; set; }
        public string Message { get; set; } = "";
    }

    private static readonly string RunsPath =
        Path.Combine(ConfigService.BaseDirectory, "logs", "attendance-runs.json");

    /// <summary>串行探活（设备侧并发弱，而且要让每台的 RTT 有意义）。</summary>
    public static async Task<List<ProbeRow>> ProbeAsync(IEnumerable<AttDevice> devices, int timeoutMs, CancellationToken ct)
    {
        var list = new List<ProbeRow>();
        foreach (var dev in devices)
        {
            ct.ThrowIfCancellationRequested();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var online = false;
            var error = "";
            using var client = new TcpClient();
            try
            {
                var connect = client.ConnectAsync(dev.Ip, dev.Port > 0 ? dev.Port : 4370, ct).AsTask();
                if (await Task.WhenAny(connect, Task.Delay(timeoutMs, ct)) == connect)
                {
                    await connect;
                    online = client.Connected;
                }
                else
                {
                    error = "连接超时";
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                error = ex.InnerException?.Message ?? ex.Message;
            }
            sw.Stop();

            list.Add(new ProbeRow
            {
                Ip = dev.Ip,
                Name = dev.Name,
                SourceId = dev.SourceId,
                Location = dev.Location,
                Online = online,
                Ms = sw.ElapsedMilliseconds,
                Error = online ? "" : (string.IsNullOrWhiteSpace(error) ? "不可达" : error)
            });
        }
        return list;
    }

    /// <summary>
    /// 近 7 天 / 今日打卡条数、最新一条打卡的日期，以及 HR 采集程序最后一次入库的时间
    /// （最后一项用来判断「库里今天 0 条」到底是因为没人打卡，还是采集根本没跑）。
    /// </summary>
    public static async Task<(int Week, int Today, string LastDate, string LastImport)> StatsAsync(
        string connectionString, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select " +
            "  (select count(*) from timer_original_rec where mark_date >= convert(varchar(8), dateadd(day,-7,getdate()),112)) as wk, " +
            "  (select count(*) from timer_original_rec where mark_date = convert(varchar(8), getdate(),112)) as td, " +
            "  (select max(mark_date) from timer_original_rec) as last, " +
            "  (select max(process_date + process_time) from timer_rec_process_log) as seen", conn)
        { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (0, 0, "", "");
        return (r.GetInt32(0), r.GetInt32(1),
            r.IsDBNull(2) ? "" : r.GetString(2),
            r.IsDBNull(3) ? "" : Convert.ToString(r.GetValue(3)) ?? "");
    }

    /// <summary>把 yyyymmddHHmmss（或 yyyymmdd + hhmmss）写成「12-16 18:10」。</summary>
    public static string PrettyStamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        if (s.Length < 12) return s;
        return $"{s.Substring(4, 2)}-{s.Substring(6, 2)} {s.Substring(8, 2)}:{s.Substring(10, 2)}";
    }

    /// <summary>某天的打卡明细（默认当天，最多 500 条），姓名/部门按卡号关联员工档。</summary>
    public static async Task<List<PunchRow>> PunchesAsync(string connectionString, string? yyyymmdd, CancellationToken ct)
    {
        var day = string.IsNullOrWhiteSpace(yyyymmdd) || yyyymmdd.Length != 8
            ? DateTime.Today.ToString("yyyyMMdd")
            : yyyymmdd;

        const string sql = """
            select top 500 a.mark_date, a.mark_time, a.card_no, a.source_id, isnull(a.ip,'') ip,
                   isnull(e.emp_id,'') emp, isnull(e.name,'') nm,
                   isnull(d.dept_name, isnull(e.dept_id,'')) dept
              from timer_original_rec a
              left join emp e on e.emp_card_no = a.card_no
              left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d
                     on d.dept_id = e.dept_id
             where a.mark_date = @day
             order by a.mark_time desc
            """;

        var list = new List<PunchRow>();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@day", day);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new PunchRow
            {
                MarkDate = r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                MarkTime = r.IsDBNull(1) ? "" : r.GetString(1).Trim(),
                Card = r.IsDBNull(2) ? "" : r.GetString(2).Trim(),
                SourceId = r.IsDBNull(3) ? "" : r.GetString(3).Trim(),
                Ip = r.IsDBNull(4) ? "" : r.GetString(4).Trim(),
                EmpId = r.IsDBNull(5) ? "" : r.GetString(5).Trim(),
                Name = r.IsDBNull(6) ? "" : r.GetString(6).Trim(),
                Dept = r.IsDBNull(7) ? "" : r.GetString(7).Trim()
            });
        }
        return list;
    }

    // ---------- 每台考勤机采到多少条 ----------

    /// <summary>一台机器在一次采集里的战果：今天多少条、比上次多了多少。</summary>
    public sealed class DeviceCountRow
    {
        public string SourceId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Ip { get; init; } = "";
        public string Location { get; init; } = "";
        public bool Online { get; init; }
        public long Ms { get; init; }
        public string Error { get; init; } = "";
        /// <summary>今天这台机器在库里的打卡条数。</summary>
        public int Today { get; set; }
        /// <summary>近 7 天条数。</summary>
        public int Week { get; set; }
        /// <summary>这台机器今天最后一条打卡 HH:mm:ss。</summary>
        public string LastTime { get; set; } = "";
        /// <summary>库里这台机器最近一条打卡是哪天（yyyymmdd，可能是前几天）。</summary>
        public string LastDay { get; set; } = "";
        /// <summary>那天的最后一条打卡 HH:mm:ss。</summary>
        public string LastDayTime { get; set; } = "";
        /// <summary>相对上次采集新增多少条。</summary>
        public int Delta { get; set; }

        /// <summary>
        /// 「最近一条打卡」怎么显示：今天有就打今天的时刻；今天就别硬说没人打，
        /// 库里明明有前几天的记录，就把那一天的时刻摆出来（例如「昨天 21:00」）。
        /// </summary>
        public string LastText
        {
            get
            {
                if (!Online) return "离线";
                if (Today > 0 && LastTime.Length >= 4) return "今天 " + Hm(LastTime);
                if (string.IsNullOrWhiteSpace(LastDay)) return "近 7 天无记录";

                string day;
                if (DateTime.TryParseExact(LastDay, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var d))
                    day = d.Date == DateTime.Today.AddDays(-1) ? "昨天" : d.ToString("MM-dd");
                else
                    day = LastDay;

                var hm = LastDayTime.Length >= 4 ? Hm(LastDayTime) : "";
                return string.IsNullOrEmpty(hm) ? day : $"{day} {hm}";
            }
        }

        private static string Hm(string t) =>
            t.Length >= 4 ? $"{t[..2]}:{t.Substring(2, 2)}" : t;
        public string DeltaText => Delta > 0 ? $"+{Delta}" : (Delta == 0 ? "0" : Delta.ToString());
        public bool HasData => Today > 0;
    }

    private static readonly string SnapshotPath =
        Path.Combine(ConfigService.BaseDirectory, "logs", "attendance-device-snapshot.json");

    private sealed class Snapshot
    {
        public string Day { get; set; } = "";
        public Dictionary<string, int> Counts { get; set; } = new();
    }

    /// <summary>
    /// 按 source_id 统计今天 / 近 7 天的打卡条数、今天的最后一条，以及最近一天的最后一条
    /// （今天没有打卡时，也要能说清「这台机最后一次有人打卡是什么时候」）。
    /// </summary>
    public static async Task<Dictionary<string, SourceCount>> CountsBySourceAsync(
        string connectionString, CancellationToken ct)
    {
        const string sql = """
            with w as (
                select isnull(source_id,'') sid, mark_date, mark_time
                  from timer_original_rec
                 where mark_date >= @from7
            ), agg as (
                select sid,
                       sum(case when mark_date = @today then 1 else 0 end) today_cnt,
                       count(*) week_cnt,
                       max(mark_date) last_day
                  from w
                 group by sid
            ), lastrec as (
                select w.sid, max(w.mark_time) last_t
                  from w join agg a on a.sid = w.sid and a.last_day = w.mark_date
                 group by w.sid
            )
            select a.sid, a.today_cnt, a.week_cnt, isnull(l.last_t,'') last_t, a.last_day
              from agg a left join lastrec l on l.sid = a.sid
            """;

        var today = DateTime.Today.ToString("yyyyMMdd");
        var from7 = DateTime.Today.AddDays(-7).ToString("yyyyMMdd");
        var map = new Dictionary<string, SourceCount>();

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@today", today);
        cmd.Parameters.AddWithValue("@from7", from7);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var sid = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            var tc = r.IsDBNull(1) ? 0 : Convert.ToInt32(r.GetValue(1));
            var wc = r.IsDBNull(2) ? 0 : Convert.ToInt32(r.GetValue(2));
            var lastT = r.IsDBNull(3) ? "" : r.GetString(3).Trim();
            var lastDay = r.IsDBNull(4) ? "" : r.GetString(4).Trim();
            map[sid] = new SourceCount
            {
                Today = tc,
                Week = wc,
                TodayLast = lastDay == today ? lastT : "",
                LastDay = lastDay,
                LastDayTime = lastT
            };
        }
        return map;
    }

    /// <summary>一台设备（一个 source_id）在库里的打卡条数摘要。</summary>
    public sealed class SourceCount
    {
        public int Today { get; init; }
        public int Week { get; init; }
        public string TodayLast { get; init; } = "";
        public string LastDay { get; init; } = "";
        public string LastDayTime { get; init; } = "";
    }

    private static Snapshot LoadSnapshot()
    {
        try
        {
            if (!File.Exists(SnapshotPath)) return new Snapshot();
            return JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(SnapshotPath, Encoding.UTF8)) ?? new Snapshot();
        }
        catch
        {
            return new Snapshot();
        }
    }

    private static void SaveSnapshot(Snapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SnapshotPath)!);
            File.WriteAllText(SnapshotPath, JsonSerializer.Serialize(snapshot), new UTF8Encoding(false));
        }
        catch
        {
            // 快照只是用来算增量，写不进去不影响采集
        }
    }

    /// <summary>
    /// 把设备探活结果和打卡条数拼成一张表：每台机今天采到多少、比上次多多少。
    /// 第一次采（或跨天）时增量按今天全量算。
    /// </summary>
    public static async Task<List<DeviceCountRow>> DeviceCountsAsync(
        AppConfig config, List<ProbeRow> probes, string connectionString, CancellationToken ct)
    {
        var counts = string.IsNullOrWhiteSpace(connectionString)
            ? new Dictionary<string, SourceCount>()
            : await CountsBySourceAsync(connectionString, ct);

        var today = DateTime.Today.ToString("yyyyMMdd");
        var snap = LoadSnapshot();
        var sameDay = snap.Day == today;

        var list = new List<DeviceCountRow>();
        foreach (var p in probes)
        {
            counts.TryGetValue(p.SourceId, out var c);
            var prev = sameDay && snap.Counts.TryGetValue(p.SourceId, out var v) ? v : 0;
            list.Add(new DeviceCountRow
            {
                SourceId = p.SourceId,
                Name = p.Name,
                Ip = p.Ip,
                Location = p.Location,
                Online = p.Online,
                Ms = p.Ms,
                Error = p.Error,
                Today = c?.Today ?? 0,
                Week = c?.Week ?? 0,
                LastTime = c?.TodayLast ?? "",
                LastDay = c?.LastDay ?? "",
                LastDayTime = c?.LastDayTime ?? "",
                Delta = Math.Max(0, (c?.Today ?? 0) - prev)
            });
        }

        // 库里出现、但设备清单里没配的源，也列出来，免得漏看
        foreach (var kv in counts.Where(kv => list.All(x => x.SourceId != kv.Key) && kv.Value.Today > 0))
        {
            list.Add(new DeviceCountRow
            {
                SourceId = kv.Key,
                Name = string.IsNullOrWhiteSpace(kv.Key) ? "未标来源" : $"设备 {kv.Key}",
                Ip = "—",
                Location = "设备清单里没有这个源",
                Online = true,
                Today = kv.Value.Today,
                Week = kv.Value.Week,
                LastTime = kv.Value.TodayLast,
                LastDay = kv.Value.LastDay,
                LastDayTime = kv.Value.LastDayTime,
                Delta = sameDay && snap.Counts.TryGetValue(kv.Key, out var pv) ? Math.Max(0, kv.Value.Today - pv) : kv.Value.Today
            });
        }

        // 记录本次快照，下次算增量用
        var next = new Snapshot { Day = today, Counts = new Dictionary<string, int>() };
        foreach (var row in list) next.Counts[row.SourceId] = row.Today;
        SaveSnapshot(next);

        return list;
    }

    /// <summary>HR 的日台帐（timer_list）当天处理出多少行，用来和工具这边对账。</summary>
    public static async Task<(int Rows, string LastProcess)> LedgerAsync(
        string connectionString, string yyyymmdd, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select (select count(*) from timer_list where class_date = @d), " +
            "       (select max(create_date + create_time) from timer_rec_process_log where beg_date <= @d)", conn)
        { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@d", yyyymmdd);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (0, "");
        var rows = Convert.ToInt32(r.GetValue(0));
        var last = r.IsDBNull(1) ? "" : Convert.ToString(r.GetValue(1)) ?? "";
        return (rows, last);
    }

    // ---------- 考勤处理：按人按日汇总 ----------

    /// <summary>一个人的一天的考勤处理结果（入账前直接看这行）。</summary>
    public sealed class DaySummaryRow
    {
        public string EmpId { get; init; } = "";
        public string Card { get; init; } = "";
        public string Name { get; init; } = "";
        public string Dept { get; init; } = "";
        public string DeptId { get; init; } = "";
        /// <summary>20261216</summary>
        public string MarkDate { get; init; } = "";
        /// <summary>083012</summary>
        public string FirstTime { get; init; } = "";
        /// <summary>175509 / 只有一次打卡时为空</summary>
        public string LastTime { get; init; } = "";
        public int Punches { get; init; }
        /// <summary>首末之间的小时数（保留两位，跨零点按 0 处理）</summary>
        public double Hours { get; init; }
        /// <summary>正常 / 迟到 / 早退 / 迟到·早退 / 缺卡</summary>
        public string State { get; init; } = "";

        public string Day => MarkDate.Length == 8
            ? $"{MarkDate[..4]}-{MarkDate.Substring(4, 2)}-{MarkDate.Substring(6, 2)}"
            : MarkDate;

        public string Clock(string raw) =>
            raw.Length >= 4 ? $"{raw[..2]}:{raw.Substring(2, 2)}" : raw;

        public string InTime => Clock(FirstTime);

        public string OutTime => string.IsNullOrWhiteSpace(LastTime) ? "—" : Clock(LastTime);

        public string HoursText => Hours <= 0 ? "—" : Hours.ToString("0.00");

        /// <summary>缺卡 / 迟到 / 早退 / 迟到·早退 才算异常，正常与进行中不算。</summary>
        public bool Abnormal => State is not ("正常" or "进行中");
    }

    /// <summary>
    /// 按「人 + 日」把打卡正本折成一行：首次、末次、次数、工时，并按班次时间判迟到/早退/缺卡。
    /// 只读 timer_original_rec 和 emp，不改任何数据。
    /// </summary>
    public static async Task<List<DaySummaryRow>> DaySummaryAsync(
        string connectionString, string fromDay, string toDay, AttendanceSettings settings, CancellationToken ct)
    {
        const string sql = """
            select a.card_no, a.mark_date,
                   min(a.mark_time) first_t, max(a.mark_time) last_t,
                   count(distinct a.mark_time) cnt,
                   isnull(max(e.emp_id),'') emp, isnull(max(e.name),'') nm,
                   isnull(max(e.dept_id),'') dept_id,
                   isnull(max(d.dept_name), isnull(max(e.dept_id),'')) dept_nm
              from timer_original_rec a
              left join emp e on e.emp_card_no = a.card_no
              left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d
                     on d.dept_id = e.dept_id
             where a.mark_date >= @from and a.mark_date <= @to
             group by a.card_no, a.mark_date
             order by a.mark_date desc, emp, first_t
            """;

        var startMin = ParseClock(settings.ShiftStart, 8 * 60);
        var endMin = ParseClock(settings.ShiftEnd, 17 * 60 + 30);
        var grace = Math.Max(0, settings.GraceMinutes);
        var today = DateTime.Today.ToString("yyyyMMdd");
        var nowMin = DateTime.Now.Hour * 60 + DateTime.Now.Minute;

        var list = new List<DaySummaryRow>();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 180 };
        cmd.Parameters.AddWithValue("@from", fromDay);
        cmd.Parameters.AddWithValue("@to", toDay);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var card = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            var day = r.IsDBNull(1) ? "" : r.GetString(1).Trim();
            var first = r.IsDBNull(2) ? "" : r.GetString(2).Trim();
            var last = r.IsDBNull(3) ? "" : r.GetString(3).Trim();
            var cnt = r.GetInt32(4);

            var inMin = ParseClock(first, -1);
            var outMin = ParseClock(last, -1);
            var single = cnt <= 1 || first == last;

            var hours = 0d;
            if (!single && inMin >= 0 && outMin > inMin)
                hours = Math.Round((outMin - inMin) / 60d, 2);

            var late = inMin >= 0 && inMin > startMin + grace;
            var early = !single && outMin >= 0 && outMin < endMin - grace;

            // 今天还没到下班点：数据本身不完整，单次打卡与未打下班卡都标「进行中」，
            // 避免把当天还没走的人误判成缺卡/早退；历史日期照常判缺卡、早退。
            var inProgressDay = day == today && nowMin < endMin - grace;
            var pending = inProgressDay && !late;

            var state = single
                ? (inProgressDay ? "进行中" : "缺卡")
                : late && pending ? "迟到"
                : late && early ? "迟到·早退"
                : late ? "迟到"
                : pending ? "进行中"
                : early ? "早退"
                : "正常";

            list.Add(new DaySummaryRow
            {
                Card = card,
                MarkDate = day,
                FirstTime = first,
                LastTime = single ? "" : last,
                Punches = cnt,
                Hours = hours,
                State = state,
                EmpId = r.IsDBNull(5) ? "" : r.GetString(5).Trim(),
                Name = r.IsDBNull(6) ? "" : r.GetString(6).Trim(),
                DeptId = r.IsDBNull(7) ? "" : r.GetString(7).Trim(),
                Dept = r.IsDBNull(8) ? "" : r.GetString(8).Trim()
            });
        }
        return list;
    }

    /// <summary>把 08:00 / 8:00 / 080000 这类写法折成当天分钟数；解析不出返回 fallback。</summary>
    public static int ParseClock(string? text, int fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var raw = text.Trim().Replace("：", ":").Replace(".", ":");

        // 没有分隔符的纯数字：080000 / 0800 / 800
        if (!raw.Contains(':'))
        {
            if (!raw.All(char.IsDigit)) return fallback;
            if (raw.Length >= 5)
            {
                // HHmmss
                if (!int.TryParse(raw[..2], out var hh) || !int.TryParse(raw.Substring(2, 2), out var mm)) return fallback;
                return hh is >= 0 and <= 23 && mm is >= 0 and <= 59 ? hh * 60 + mm : fallback;
            }
            if (raw.Length == 4)
            {
                if (!int.TryParse(raw[..2], out var hh) || !int.TryParse(raw.Substring(2, 2), out var mm)) return fallback;
                return hh is >= 0 and <= 23 && mm is >= 0 and <= 59 ? hh * 60 + mm : fallback;
            }
            return int.TryParse(raw, out var h3) && h3 is >= 0 and <= 23 ? h3 * 60 : fallback;
        }

        var parts = raw.Split(':');
        if (!int.TryParse(parts[0], out var h) || h < 0 || h > 23) return fallback;
        var m = 0;
        if (parts.Length > 1 && !int.TryParse(parts[1], out m)) return fallback;
        if (m < 0 || m > 59) return fallback;
        return h * 60 + m;
    }

    // ---------- 采集记录（本地 JSON，最近 100 条） ----------

    public static List<RunRow> LoadRuns()
    {
        try
        {
            if (!File.Exists(RunsPath)) return new List<RunRow>();
            var json = File.ReadAllText(RunsPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<RunRow>>(json) ?? new List<RunRow>();
        }
        catch
        {
            return new List<RunRow>();
        }
    }

    public static void AppendRun(RunRow run)
    {
        try
        {
            var runs = LoadRuns();
            runs.Insert(0, run);
            if (runs.Count > 100) runs = runs.Take(100).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(RunsPath)!);
            File.WriteAllText(RunsPath, JsonSerializer.Serialize(runs, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch
        {
            // 记录写不进去不影响采集本身
        }
    }

    // ---------- 设备直采（中控机 → 打卡正本） ----------

    /// <summary>一次直采的结果：这次到底去设备上拉没拉、拉回来几条。</summary>
    public sealed class SyncOutcome
    {
        public bool Ran { get; init; }
        public bool Ok { get; init; }
        public int ExitCode { get; init; }
        public long Ms { get; init; }
        /// <summary>能直接给用户看的一行（新增了几条）。</summary>
        public string Summary { get; init; } = "";
        /// <summary>脚本输出的最后几行，出错时贴出来。</summary>
        public string Tail { get; init; } = "";
    }

    /// <summary>
    /// 跑一次设备直采脚本（默认 C:\hrm_zk\zk_sync.js --refresh）：把设备上的新打卡写进打卡正本。
    /// 没配脚本就不跑，只核对库。
    /// </summary>
    public static SyncOutcome RunDeviceSync(AppConfig config, CancellationToken ct)
    {
        var s = config.Attendance;
        if (string.IsNullOrWhiteSpace(s.SyncScript))
            return new SyncOutcome { Ran = false, Ok = true, Summary = "未配置设备直采脚本" };
        if (!File.Exists(s.SyncScript))
            return new SyncOutcome { Ran = false, Ok = false, Summary = "直采脚本不存在：" + s.SyncScript };

        var node = string.IsNullOrWhiteSpace(s.SyncNode) ? "node" : s.SyncNode;
        var dir = Path.GetDirectoryName(s.SyncScript);
        var ext = Path.GetExtension(s.SyncScript).ToLowerInvariant();
        var isBatch = ext is ".cmd" or ".bat";
        if (isBatch) { node = "cmd.exe"; }
        var psi = new System.Diagnostics.ProcessStartInfo(node,
            isBatch ? $"/c \"{s.SyncScript}\" --refresh" : $"\"{s.SyncScript}\" --refresh")
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(dir) ? ConfigService.BaseDirectory : dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outSb = new StringBuilder();
        var errSb = new StringBuilder();
        try
        {
            using var p = new System.Diagnostics.Process { StartInfo = psi };
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (outSb) outSb.AppendLine(e.Data); } };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (errSb) errSb.AppendLine(e.Data); } };

            if (!p.Start())
                return new SyncOutcome { Ran = false, Ok = false, Summary = "直采脚本启动失败（node 路径对吗？）" };

            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            var timeout = Math.Max(30, s.SyncTimeoutSeconds);
            if (!p.WaitForExit(timeout * 1000))
            {
                try { p.Kill(true); } catch { /* 已经退了 */ }
                sw.Stop();
                return new SyncOutcome
                {
                    Ran = true,
                    Ok = false,
                    ExitCode = -1,
                    Ms = sw.ElapsedMilliseconds,
                    Summary = $"直采超时（>{timeout}s）已中止",
                    Tail = TailOf(outSb.ToString(), errSb.ToString())
                };
            }

            sw.Stop();
            var text = outSb.ToString();
            var picked = text.Split('\n')
                .Select(x => x.Trim())
                .Where(x => x.StartsWith("[完成]") || x.StartsWith("需新增") || x.Contains("读取失败") || x.StartsWith("采集失败"))
                .ToList();
            var summary = picked.Count > 0 ? string.Join("；", picked) : "";
            if (summary.Length == 0)
            {
                var lastLine = text.Split('\n').Select(x => x.Trim()).LastOrDefault(x => x.Length > 0);
                summary = string.IsNullOrEmpty(lastLine) ? $"直采结束 code={p.ExitCode}" : lastLine;
            }
            return new SyncOutcome
            {
                Ran = true,
                Ok = p.ExitCode == 0,
                ExitCode = p.ExitCode,
                Ms = sw.ElapsedMilliseconds,
                Summary = summary,
                Tail = TailOf(text, errSb.ToString())
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new SyncOutcome
            {
                Ran = true,
                Ok = false,
                ExitCode = -1,
                Ms = sw.ElapsedMilliseconds,
                Summary = "直采跑不起来：" + ex.Message,
                Tail = TailOf(outSb.ToString(), errSb.ToString())
            };
        }
    }

    private static string TailOf(string stdout, string stderr)
    {
        var all = (stdout + (string.IsNullOrWhiteSpace(stderr) ? "" : "\n" + stderr)).Trim();
        if (all.Length == 0) return "";
        return string.Join("\n", all.Split('\n').TakeLast(6)).Trim();
    }

    /// <summary>
    /// 启动时兜底：直采守护进程（zk_daemon.js，10 分钟一轮）如果没在跑，就把它拉起来。
    /// 判断依据是 daemon.log 最近有没有更新——20 分钟没动就认为它死了。
    /// </summary>
    public static bool EnsureSyncDaemon(AppConfig config, out string message)
    {
        message = "";
        var s = config.Attendance;
        if (string.IsNullOrWhiteSpace(s.SyncScript)) return false;

        var dir = Path.GetDirectoryName(s.SyncScript);
        if (string.IsNullOrWhiteSpace(dir)) return false;

        var daemon = Path.Combine(dir, "zk_daemon.js");
        if (!File.Exists(daemon)) return false;

        var log = Path.Combine(dir, "daemon.log");
        if (File.Exists(log) && DateTime.Now - File.GetLastWriteTime(log) < TimeSpan.FromMinutes(20))
            return false;

        try
        {
            var node = string.IsNullOrWhiteSpace(s.SyncNode) ? "node" : s.SyncNode;
            var psi = new System.Diagnostics.ProcessStartInfo(node, $"\"{daemon}\"")
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            System.Diagnostics.Process.Start(psi);
            message = "直采守护进程没在跑，已重新拉起（每 10 分钟一轮）";
            return true;
        }
        catch (Exception ex)
        {
            message = "直采守护进程拉起失败：" + ex.Message;
            return false;
        }
    }

    // ---------- 一次完整执行（界面按钮与全局定时共用） ----------

    public sealed class CollectOutcome
    {
        public List<ProbeRow> Probes { get; init; } = new();
        /// <summary>逐台：今天采到多少条、比上次多多少（用于采集成功弹窗）。</summary>
        public List<DeviceCountRow> Devices { get; init; } = new();
        public int Week { get; init; }
        public int Today { get; init; }
        public string LastDate { get; init; } = "";
        /// <summary>HR 采集程序最后一次入库的时间（process_date+process_time）。</summary>
        public string LastImport { get; init; } = "";
        /// <summary>库里今天 0 条时，把「为什么是 0」说清楚；正常时为空。</summary>
        public string Diagnosis { get; init; } = "";
        /// <summary>这次有没有去设备上直采。</summary>
        public bool SyncRan { get; init; }
        public bool SyncOk { get; init; } = true;
        /// <summary>直采的一句话结果（新增几条 / 为什么失败）。</summary>
        public string SyncSummary { get; init; } = "";
        public bool DbOk { get; init; }
        public string DbError { get; init; } = "";
        public RunRow Run { get; init; } = new();
    }

    /// <summary>只探活；record=true 时写一条「检测」记录。</summary>
    public static async Task<CollectOutcome> ProbeOnceAsync(AppConfig config, bool record, CancellationToken ct)
    {
        var devices = config.Attendance.Devices;
        var probes = await ProbeAsync(devices, config.Attendance.ProbeTimeoutMs, ct);
        var online = probes.Count(x => x.Online);

        var run = new RunRow
        {
            At = DateTime.Now.ToString("MM-dd HH:mm:ss"),
            Kind = "检测",
            Total = probes.Count,
            Online = online,
            Rows = 0,
            Ok = online == probes.Count,
            Message = online == probes.Count
                ? $"在线 {online}/{probes.Count}"
                : $"在线 {online}/{probes.Count}，离线：{string.Join("、", probes.Where(x => !x.Online).Select(x => x.Name))}"
        };
        if (record) AppendRun(run);

        return new CollectOutcome { Probes = probes, Run = run, DbOk = true };
    }

    /// <summary>探活 + （配了直采就先直采）+ 核对打卡正本，写一条「采集」记录。</summary>
    public static async Task<CollectOutcome> CollectOnceAsync(AppConfig config, string kind, CancellationToken ct)
    {
        // 先把设备上的新打卡搬进库（配了直采脚本才有这一步），然后再统计，这样「采集」是真的采
        var sync = await Task.Run(() => RunDeviceSync(config, ct), ct);

        var probes = await ProbeAsync(config.Attendance.Devices, config.Attendance.ProbeTimeoutMs, ct);
        var online = probes.Count(x => x.Online);

        var cs = ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs))
        {
            var bad = new RunRow
            {
                At = DateTime.Now.ToString("MM-dd HH:mm:ss"),
                Kind = kind,
                Total = probes.Count,
                Online = online,
                Ok = false,
                Message = "未配置数据库连接，无法核对打卡正本"
            };
            AppendRun(bad);
            return new CollectOutcome { Probes = probes, Run = bad, DbOk = false, DbError = "未配置数据库连接" };
        }

        int week, today;
        string last, lastImport;
        try
        {
            (week, today, last, lastImport) = await StatsAsync(cs, ct);
        }
        catch (Exception ex)
        {
            var failed = new RunRow
            {
                At = DateTime.Now.ToString("MM-dd HH:mm:ss"),
                Kind = kind,
                Total = probes.Count,
                Online = online,
                Ok = false,
                Message = "读取打卡正本失败：" + ex.Message
            };
            AppendRun(failed);
            return new CollectOutcome { Probes = probes, Run = failed, DbOk = false, DbError = ex.Message };
        }

        // 先当兜底：逐台统计失败也有一条记录
        var run = new RunRow
        {
            At = DateTime.Now.ToString("MM-dd HH:mm:ss"),
            Kind = kind,
            Total = probes.Count,
            Online = online,
            Rows = 0,
            Ok = online > 0,
            Message = $"在线 {online}/{probes.Count}；打卡正本近 7 天 {week:N0} 条，无需搬运"
        };

        List<DeviceCountRow> devices;
        var syncText = sync.Ran ? $"；直采：{sync.Summary}" : "";
        try
        {
            devices = await DeviceCountsAsync(config, probes, cs, ct);
            var added = devices.Sum(d => d.Delta);
            var todaySum = devices.Sum(d => d.Today);
            run = new RunRow
            {
                At = run.At,
                Kind = kind,
                Total = probes.Count,
                Online = online,
                Rows = todaySum,
                Ok = online > 0 && (!sync.Ran || sync.Ok),
                Message = $"在线 {online}/{probes.Count}；今日各机合计 {todaySum:N0} 条（本次新增 {added:N0}）；近 7 天 {week:N0} 条{syncText}"
            };
        }
        catch
        {
            devices = new List<DeviceCountRow>();
        }

        // 一次采集只写一条记录（以前先写占位再写结果，日志里会重复两条）
        AppendRun(run);

        // 库里今天一条都没有、但近 7 天有数据：分「直采跑过」和「没跑」两种说法，别一律说成「没人打卡」
        var diagnosis = "";
        if (today == 0 && week > 0)
        {
            if (sync.Ran && sync.Ok)
                diagnosis = $"刚去过设备上拉数据：今天设备那边还没有新打卡（库内最新 {PrettyStamp(last + "000000")}）。" +
                            "如果是上班时间，先看看考勤机的日期时间对不对。";
            else if (sync.Ran)
                diagnosis = $"设备直采失败了：{sync.Summary}。" +
                            (string.IsNullOrWhiteSpace(sync.Tail) ? "" : $"\n{sync.Tail}") +
                            " 修好后点「采集」会重跑。";
            else
            {
                var seen = PrettyStamp(lastImport);
                diagnosis = "今天库里还是 0 条，可设备都在线、近 7 天有 " + week.ToString("N0") + " 条：" +
                            "打卡还在考勤机里，没被搬进库。HR 采集程序" +
                            (string.IsNullOrEmpty(seen) ? "今天没有跑过。" : $"最后一次入库是 {seen}，今天还没跑。") +
                            " 在「设置 → 考勤与采集」里填上设备直采脚本（zk_sync.js），以后点「采集」会自己去设备上拉。";
            }
        }

        return new CollectOutcome
        {
            Probes = probes,
            Devices = devices,
            Week = week,
            Today = today,
            LastDate = last,
            LastImport = lastImport,
            Diagnosis = diagnosis,
            SyncRan = sync.Ran,
            SyncOk = sync.Ok,
            SyncSummary = sync.Summary,
            DbOk = true,
            Run = run
        };
    }

    /// <summary>打卡正本用哪个库：Attendance.ConnectionString 优先，否则取第一个填了连接串的 SQL Server 目标。</summary>
    public static string ResolveConnectionString(AppConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Attendance.ConnectionString))
            return config.Attendance.ConnectionString;

        return config.Targets
            .Where(t => !t.IsAccess && !string.IsNullOrWhiteSpace(t.ConnectionString))
            .Select(t => t.ConnectionString)
            .FirstOrDefault() ?? "";
    }

    public static string SourceName(AppConfig config, string sourceId)
    {
        var hit = config.Attendance.Devices.FirstOrDefault(d => d.SourceId == sourceId);
        return hit is null ? (string.IsNullOrWhiteSpace(sourceId) ? "—" : $"设备 {sourceId}") : hit.Name;
    }
}
