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
                   isnull(e.emp_id,'') emp, isnull(e.name,'') nm, isnull(e.dept_id,'') dept
              from timer_original_rec a
              left join emp e on e.emp_card_no = a.card_no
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
        AppendRun(run);

        return new CollectOutcome
        {
            Probes = probes,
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
