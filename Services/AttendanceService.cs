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

    /// <summary>近 7 天 / 今日打卡条数，以及最新一条打卡的日期。</summary>
    public static async Task<(int Week, int Today, string LastDate)> StatsAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select " +
            "  (select count(*) from timer_original_rec where mark_date >= convert(varchar(8), dateadd(day,-7,getdate()),112)) as wk, " +
            "  (select count(*) from timer_original_rec where mark_date = convert(varchar(8), getdate(),112)) as td, " +
            "  (select max(mark_date) from timer_original_rec) as last", conn)
        { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (0, 0, "");
        return (r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? "" : r.GetString(2));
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
        /// <summary>相对上次采集新增多少条。</summary>
        public int Delta { get; set; }

        public string LastText => string.IsNullOrWhiteSpace(LastTime) ? "今天还没人打" : LastTime;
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

    /// <summary>按 source_id 统计今天 / 近 7 天的打卡条数（只读）。</summary>
    public static async Task<Dictionary<string, (int Today, int Week, string LastTime)>> CountsBySourceAsync(
        string connectionString, CancellationToken ct)
    {
        const string sql = """
            select isnull(source_id,'') sid,
                   sum(case when mark_date = @today then 1 else 0 end) today_cnt,
                   count(*) week_cnt,
                   max(case when mark_date = @today then mark_time end) last_t
              from timer_original_rec
             where mark_date >= @from7
             group by source_id
            """;

        var today = DateTime.Today.ToString("yyyyMMdd");
        var from7 = DateTime.Today.AddDays(-7).ToString("yyyyMMdd");
        var map = new Dictionary<string, (int, int, string)>();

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
            var lastRaw = r.IsDBNull(3) ? "" : r.GetString(3).Trim();
            var last = lastRaw.Length >= 6 ? $"{lastRaw[..2]}:{lastRaw.Substring(2, 2)}:{lastRaw.Substring(4, 2)}" : lastRaw;
            map[sid] = (tc, wc, last);
        }
        return map;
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
            ? new Dictionary<string, (int, int, string)>()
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
                Today = c.Item1,
                Week = c.Item2,
                LastTime = c.Item3 ?? "",
                Delta = Math.Max(0, c.Item1 - prev)
            });
        }

        // 库里出现、但设备清单里没配的源，也列出来，免得漏看
        foreach (var kv in counts.Where(kv => list.All(x => x.SourceId != kv.Key) && kv.Value.Item1 > 0))
        {
            list.Add(new DeviceCountRow
            {
                SourceId = kv.Key,
                Name = string.IsNullOrWhiteSpace(kv.Key) ? "未标来源" : $"设备 {kv.Key}",
                Ip = "—",
                Location = "设备清单里没有这个源",
                Online = true,
                Today = kv.Value.Item1,
                Week = kv.Value.Item2,
                LastTime = kv.Value.Item3 ?? "",
                Delta = sameDay && snap.Counts.TryGetValue(kv.Key, out var pv) ? Math.Max(0, kv.Value.Item1 - pv) : kv.Value.Item1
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

    // ---------- 一次完整执行（界面按钮与全局定时共用） ----------

    public sealed class CollectOutcome
    {
        public List<ProbeRow> Probes { get; init; } = new();
        /// <summary>逐台：今天采到多少条、比上次多多少（用于采集成功弹窗）。</summary>
        public List<DeviceCountRow> Devices { get; init; } = new();
        public int Week { get; init; }
        public int Today { get; init; }
        public string LastDate { get; init; } = "";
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

    /// <summary>探活 + 核对打卡正本，写一条「采集」记录。打卡只读，不搬运。</summary>
    public static async Task<CollectOutcome> CollectOnceAsync(AppConfig config, string kind, CancellationToken ct)
    {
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
        string last;
        try
        {
            (week, today, last) = await StatsAsync(cs, ct);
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
                Ok = online > 0,
                Message = $"在线 {online}/{probes.Count}；今日各机合计 {todaySum:N0} 条（本次新增 {added:N0}）；近 7 天 {week:N0} 条"
            };
        }
        catch
        {
            devices = new List<DeviceCountRow>();
        }

        // 一次采集只写一条记录（以前先写占位再写结果，日志里会重复两条）
        AppendRun(run);

        return new CollectOutcome
        {
            Probes = probes,
            Devices = devices,
            Week = week,
            Today = today,
            LastDate = last,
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
