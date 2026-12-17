using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DataMaintainer.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataMaintainer.Services;

/// <summary>
/// 对外服务（本机 HTTP，一个端口两条路）：
///   /mcp   —— MCP（Model Context Protocol，JSON-RPC）给豆包等智能体用；
///   /ot/*  —— 加班单网页，给各部门文员填报、主管审核。
/// 只在局域网用，不对外暴露；端口、令牌在「设置 → 接口与网页」里改。
/// </summary>
public sealed class WebHostService
{
    private WebApplication? _app;
    private Timer? _collectTimer;
    private Timer? _otTimer;
    private string _lastRemindKey = "";
    private string _lastAutoKey = "";
    private readonly Dictionary<string, (OvertimeService.OtUser User, DateTime Expire)> _sessions = new();
    private readonly Lock _lock = new();

    public bool Running => _app is not null;
    public string BaseUrl { get; private set; } = "";
    public string LastError { get; private set; } = "";
    public int Port { get; private set; }

    public AppConfig? Config { get; private set; }
    public LogService? Log { get; private set; }
    public Func<Task<string>>? CollectAsync { get; set; }

    // ---------- 启停 ----------

    public async Task<string> StartAsync(AppConfig config, LogService log, int port)
    {
        if (_app is not null) return $"已在运行：{BaseUrl}";
        Config = config;
        Log = log;
        Port = port;

        var cs = ResolveOtCs(config);
        if (!string.IsNullOrWhiteSpace(cs) && config.Web.OvertimeEnabled)
        {
            try
            {
                await OvertimeService.EnsureSchemaAsync(cs, CancellationToken.None);
            }
            catch (Exception ex)
            {
                log.Write("[服务] 加班单表初始化失败：" + ex.Message);
            }
        }

        // 默认死守配置里的端口：地址固定，书签/客户端不用跟着改。
        // 只有在设置里关掉「固定端口」时才往后面找几个，别让整个服务起不来。
        var candidates = config.Web.PortFixed
            ? new[] { port }
            : new[] { port }.Concat(Enumerable.Range(1, 9).Select(i => port + i)).ToArray();

        foreach (var p in candidates)
        {
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls($"http://0.0.0.0:{p}");
                builder.Services.AddRouting();

                var app = builder.Build();
                MapMcp(app);
                MapOvertime(app);
                MapEmployee(app);

                app.MapGet("/", () => Results.Text(
                    $"数据维护助手服务在跑。\nMCP: http://{LocalIp()}:{p}/mcp\n加班单: http://{LocalIp()}:{p}/ot\n人员信息: http://{LocalIp()}:{p}/emp\n",
                    "text/plain", Encoding.UTF8));

                await app.StartAsync();
                _app = app;
                Port = p;
                BaseUrl = $"http://{LocalIp()}:{p}";
                LastError = "";
                log.Write($"[服务] 已启动：{BaseUrl}（MCP {(config.Web.McpEnabled ? "开" : "关")} / 加班单 {(config.Web.OvertimeEnabled ? "开" : "关")}）");
                StartOvertimeTimer();
                return p == port
                    ? $"已启动：{BaseUrl}"
                    : $"端口 {port} 被占用，已自动改用 {p}：{BaseUrl}";
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _app = null;
                if (!IsPortUnusable(ex))
                {
                    log.Write("[服务] 启动失败：" + ex.Message);
                    return "启动失败：" + ex.Message;
                }
                if (config.Web.PortFixed)
                {
                    var who = DescribePortOwner(p);
                    var msg = $"端口 {p} 被占用" + (who.Length > 0 ? $"（{who}）" : "") +
                              "，服务没起来。配置里固定用这个端口（地址不漂），请关掉占用它的程序，或到「设置 → 接口与网页」换一个端口。";
                    log.Write("[服务] " + msg);
                    return "启动失败：" + msg;
                }
                log.Write($"[服务] 端口 {p} 用不了（被占用或被系统保留），换下一个");
            }
        }

        return $"启动失败：{port}~{port + 9} 这些端口都用不了，请到「设置 → 接口与网页」换一个。";
    }

    /// <summary>端口被谁占着：查 netstat 找到 PID 再问进程名，拿不到就返回空串。</summary>
    private static string DescribePortOwner(int port)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("netstat", "-ano -p TCP")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return "";
            var text = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            var needle = $":{port} ";
            foreach (var line in text.Split('\n'))
            {
                if (!line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                if (!line.Contains(needle, StringComparison.Ordinal)) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5) continue;
                if (!int.TryParse(parts[^1].Trim(), out var pid)) continue;
                try
                {
                    var owner = System.Diagnostics.Process.GetProcessById(pid);
                    var path = "";
                    try { path = owner.MainModule?.FileName ?? ""; } catch { }
                    return string.IsNullOrWhiteSpace(path) ? $"pid {pid} {owner.ProcessName}" : $"pid {pid} {owner.ProcessName}：{path}";
                }
                catch
                {
                    return $"pid {pid}";
                }
            }
        }
        catch
        {
            // 查不到就算了，提示里不带占用者
        }
        return "";
    }

    /// <summary>端口被占用 / 被系统保留（WSAEACCES）都算"换一个再试"，别的错误才真失败。</summary>
    private static bool IsPortUnusable(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException se &&
                se.SocketErrorCode is System.Net.Sockets.SocketError.AddressAlreadyInUse
                    or System.Net.Sockets.SocketError.AccessDenied)
                return true;
            if (e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public async Task StopAsync()
    {
        _collectTimer?.Dispose();
        _collectTimer = null;
        _otTimer?.Dispose();
        _otTimer = null;
        if (_app is null) return;
        try
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        catch
        {
            // 停不下来也把引用清掉
        }
        _app = null;
        BaseUrl = "";
        Log?.Write("[服务] 已停止");
    }

    /// <summary>自动审核 / 待审核提醒的对外通知（主窗口拿去写日志、弹提醒）。</summary>
    public event Action<string>? Notice;

    /// <summary>每分钟看一眼加班单：到点自动通过、到点提醒待审核。</summary>
    private void StartOvertimeTimer()
    {
        _otTimer?.Dispose();
        if (Config is not { Web.OvertimeEnabled: true }) return;
        _otTimer = new Timer(_ => _ = OtTickAsync(), null, TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1));
    }

    private async Task OtTickAsync()
    {
        var cfg = Config;
        if (cfg is null || !cfg.Web.OvertimeEnabled) return;
        var cs = ResolveOtCs(cfg);
        if (string.IsNullOrWhiteSpace(cs)) return;
        try
        {
            var day = cfg.Web.AutoApproveDay;
            if (day > 0)
            {
                var n = await OvertimeService.AutoApproveAsync(cs,
                    string.IsNullOrWhiteSpace(cfg.Web.AutoApproveNote)
                        ? $"提交满 {day} 天未审核，系统自动通过" : cfg.Web.AutoApproveNote,
                    CancellationToken.None);
                if (n > 0)
                {
                    var key = DateTime.Now.ToString("yyyyMMdd") + "auto";
                    if (key != _lastAutoKey)
                    {
                        _lastAutoKey = key;
                        Log?.Write($"[加班单] 自动通过 {n} 条：提交满 {day} 天、12:00 后一直没人审");
                        Notice?.Invoke($"加班单自动通过 {n} 条（提交满 {day} 天未审核）");
                    }
                }
            }

            // 重复提醒：每天固定几个点，只要还有待审核就提醒一次
            var now = DateTime.Now;
            foreach (var t in cfg.Web.RemindTimes ?? new List<string>())
            {
                if (!TryHm(t, out var hh, out var mm)) continue;
                if (now.Hour != hh || now.Minute != mm) continue;
                var key = now.ToString("yyyyMMdd") + t;
                if (key == _lastRemindKey) continue;
                _lastRemindKey = key;

                var admin = new OvertimeService.OtUser { Login = "scheduler", Role = "admin" };
                var (pending, first, _) = await OvertimeService.PendingAsync(cs, admin, CancellationToken.None);
                if (pending <= 0) continue;
                var tail = first is null ? "" : $"，最早 {first:MM-dd HH:mm} 自动通过";
                Log?.Write($"[加班单] 提醒（{t}）：还有 {pending} 条待审核{tail}");
                Notice?.Invoke($"加班单还有 {pending} 条待审核{tail}");
            }
        }
        catch (Exception ex)
        {
            Log?.Write("[加班单] 自动任务出错：" + ex.Message);
        }
    }

    private static bool TryHm(string s, out int hh, out int mm)
    {
        hh = -1;
        mm = -1;
        var p = (s ?? "").Trim().Split(':');
        if (p.Length != 2) return false;
        return int.TryParse(p[0], out hh) && int.TryParse(p[1], out mm)
               && hh is >= 0 and <= 23 && mm is >= 0 and <= 59;
    }

    public static string LocalIp()
    {
        try
        {
            using var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            s.Connect("8.8.8.8", 65530);
            return (s.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    // ---------- MCP 调用日志 ----------

    public sealed record McpCall(DateTime At, string Tool, string Args, long Ms, bool Ok, string Ip, string Result);

    private readonly List<McpCall> _calls = new();
    private static readonly object CallLock = new();

    /// <summary>最近的 MCP 调用（新的在前）。</summary>
    public IReadOnlyList<McpCall> RecentCalls(int take = 40)
    {
        lock (CallLock) return _calls.Skip(Math.Max(0, _calls.Count - take)).Reverse().ToList();
    }

    public int CallCount
    {
        get { lock (CallLock) return _calls.Count; }
    }

    private void RecordMcp(string tool, JsonObject? args, long ms, bool ok, string ip, string result)
    {
        var argText = args is null ? "" : args.ToJsonString();
        if (argText.Length > 300) argText = argText[..300] + "…";
        var resText = (result ?? "").Replace("\r", " ").Replace("\n", " ");
        if (resText.Length > 300) resText = resText[..300] + "…";

        var call = new McpCall(DateTime.Now, tool, argText, ms, ok, ip, resText);
        lock (CallLock)
        {
            _calls.Add(call);
            if (_calls.Count > 300) _calls.RemoveRange(0, _calls.Count - 300);
        }

        Log?.Write($"[MCP] {tool} {ms}ms {(ok ? "ok" : "err")} ip={ip}");

        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(dir);
            var line = JsonSerializer.Serialize(new
            {
                at = call.At.ToString("yyyy-MM-dd HH:mm:ss"),
                tool, args = argText, ms, ok, ip, result = resText
            });
            File.AppendAllText(Path.Combine(dir, "mcp-calls.jsonl"), line + Environment.NewLine);
        }
        catch
        {
            // 日志写不进去不影响调用
        }
    }

    /// <summary>生成一个 MCP 访问口令（24 位，去掉容易混淆的符号）。</summary>
    public static string NewToken()
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(18);
        return Convert.ToBase64String(bytes).Replace("+", "").Replace("/", "").Replace("=", "");
    }

    /// <summary>界面上只显示头尾，中间打星号：ABCD****WXYZ。</summary>
    public static string MaskToken(string? token)
    {
        var t = (token ?? "").Trim();
        if (t.Length == 0) return "（空）";
        if (t.Length <= 8) return new string('*', t.Length);
        return $"{t[..4]}{new string('*', Math.Min(10, t.Length - 8))}{t[^4..]}";
    }

    private static string ResolveOtCs(AppConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Web.OvertimeConnectionString))
            return config.Web.OvertimeConnectionString;
        return AttendanceService.ResolveConnectionString(config);
    }

    // ---------- MCP ----------

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    private void MapMcp(WebApplication app)
    {
        app.MapPost("/mcp", async (HttpContext ctx) =>
        {
            if (Config is not { Web.McpEnabled: true })
                return Results.Json(RpcError(null, -32000, "MCP 未启用"), JsonOpts);

            var tokens = Config.Web.ActiveTokens();
            if (tokens.Count > 0)
            {
                var auth = ctx.Request.Headers.Authorization.ToString().Trim();
                var ok = tokens.Any(t => string.Equals(auth, "Bearer " + t, StringComparison.Ordinal));
                if (!ok)
                    return Results.Json(RpcError(null, -32001, "令牌不对"), JsonOpts, statusCode: 401);
            }

            JsonNode? body;
            try
            {
                body = await JsonNode.ParseAsync(ctx.Request.Body);
            }
            catch
            {
                return Results.Json(RpcError(null, -32700, "JSON 解析失败"), JsonOpts);
            }

            if (body is not JsonObject req) return Results.Json(RpcError(null, -32600, "请求格式不对"), JsonOpts);

            var id = req["id"];
            var method = req["method"]?.GetValue<string>() ?? "";
            var p = req["params"] as JsonObject;

            // 通知类：不回包
            if (method.StartsWith("notifications/", StringComparison.Ordinal))
                return Results.StatusCode(202);

            switch (method)
            {
                case "initialize":
                    ctx.Response.Headers["Mcp-Session-Id"] = Guid.NewGuid().ToString("N");
                    return Results.Json(RpcOk(id, new
                    {
                        protocolVersion = "2025-06-18",
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "data-maintainer", version = UpdateService.VersionText },
                        instructions = "企业 HR 运维助手：查考勤设备、打卡明细、按人日汇总、触发采集、对账 HR 日台帐、看加班单。"
                    }), JsonOpts);

                case "ping":
                    return Results.Json(RpcOk(id, new { }), JsonOpts);

                case "tools/list":
                    return Results.Json(RpcOk(id, new { tools = McpTools.Describe() }), JsonOpts);

                case "tools/call":
                    var name = p?["name"]?.GetValue<string>() ?? "";
                    var args = p?["arguments"] as JsonObject;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
                    try
                    {
                        var text = await CallToolAsync(name, args ?? new JsonObject());
                        sw.Stop();
                        RecordMcp(name, args, sw.ElapsedMilliseconds, true, ip, text);
                        return Results.Json(RpcOk(id, new
                        {
                            content = new object[] { new { type = "text", text } },
                            isError = false
                        }), JsonOpts);
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        RecordMcp(name, args, sw.ElapsedMilliseconds, false, ip, "出错：" + ex.Message);
                        return Results.Json(RpcOk(id, new
                        {
                            content = new object[] { new { type = "text", text = "出错：" + ex.Message } },
                            isError = true
                        }), JsonOpts);
                    }

                default:
                    return Results.Json(RpcError(id, -32601, "不认识的方法：" + method), JsonOpts);
            }
        });

        app.MapGet("/mcp", () => Results.Text(
            "这是 MCP 端点，请用 POST（JSON-RPC 2.0）。示例：\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}\n", "text/plain", Encoding.UTF8));
    }

    private static JsonObject RpcOk(JsonNode? id, object result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = JsonSerializer.SerializeToNode(result)
    };

    private static JsonObject RpcError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private async Task<string> CallToolAsync(string name, JsonObject args)
    {
        var config = Config!;
        var cs = AttendanceService.ResolveConnectionString(config);
        var ct = CancellationToken.None;

        string A(string key, string fallback = "") =>
            args[key] is JsonNode n ? (n.GetValue<object>()?.ToString() ?? fallback) : fallback;

        switch (name)
        {
            case "attendance_devices":
            {
                var probes = await AttendanceService.ProbeAsync(config.Attendance.Devices,
                    config.Attendance.ProbeTimeoutMs, ct);
                var counts = string.IsNullOrWhiteSpace(cs)
                    ? new Dictionary<string, AttendanceService.SourceCount>()
                    : await AttendanceService.CountsBySourceAsync(cs, ct);
                var lines = probes.Select(p =>
                {
                    counts.TryGetValue(p.SourceId, out var c);
                    return $"{p.Name}（{p.Ip}，源{p.SourceId}）：{(p.Online ? "在线" : "离线 " + p.Error)}，" +
                           $"今日 {c?.Today ?? 0} 条，近7天 {c?.Week ?? 0} 条，今天最后 {(string.IsNullOrEmpty(c?.TodayLast) ? "—" : c!.TodayLast)}，" +
                           $"最近一天 {(string.IsNullOrEmpty(c?.LastDay) ? "—" : c!.LastDay + " " + c.LastDayTime)}";
                });
                return $"共 {probes.Count} 台，在线 {probes.Count(x => x.Online)} 台\n" + string.Join("\n", lines);
            }

            case "attendance_stats":
            {
                var (week, today, last, seen) = await AttendanceService.StatsAsync(cs, ct);
                var extra = today == 0 && week > 0
                    ? $"（今日 0 条：库里最新 {last}，HR 采集最后一次入库 {(string.IsNullOrEmpty(seen) ? "—" : AttendanceService.PrettyStamp(seen))}，今天还没跑）"
                    : "";
                return $"近 7 天打卡 {week:N0} 条；今日 {today:N0} 条；最新一条日期 {last}{extra}";
            }

            case "attendance_punches":
            {
                var day = A("day", DateTime.Today.ToString("yyyyMMdd"));
                var rows = await AttendanceService.PunchesAsync(cs, day, ct);
                var sb = new StringBuilder($"{(rows.Count == 0 ? "没有打卡" : $"共 {rows.Count} 条（最多 500）")}\n");
                foreach (var r in rows.Take(200))
                    sb.AppendLine($"{r.Day} {r.Clock} {r.EmpId} {r.Name} {r.Dept} 卡号{r.Card} 设备{AttendanceService.SourceName(config, r.SourceId)}");
                return sb.ToString().TrimEnd();
            }

            case "attendance_summary":
            {
                var days = int.TryParse(A("days", "7"), out var d) ? Math.Clamp(d, 1, 31) : 7;
                var to = DateTime.Today;
                var from = to.AddDays(-(days - 1));
                var fromDay = A("from", from.ToString("yyyyMMdd"));
                var toDay = A("to", to.ToString("yyyyMMdd"));
                var badOnly = A("bad_only") is "true" or "1";
                var rows = await AttendanceService.DaySummaryAsync(cs, fromDay, toDay, config.Attendance, ct);
                var show = badOnly ? rows.Where(r => r.Abnormal).ToList() : rows;
                var sb = new StringBuilder();
                sb.AppendLine($"{fromDay}~{toDay} 处理 {rows.Count} 人日，出勤 {rows.Select(r => r.Card).Distinct().Count()} 人，" +
                              $"工时 {rows.Sum(r => r.Hours):0.0} h，异常 {rows.Count(r => r.Abnormal)} 条");
                foreach (var r in show.Take(200))
                    sb.AppendLine($"{r.Day} {r.EmpId} {r.Name} {r.Dept} 上班{r.InTime} 下班{r.OutTime} 工时{r.HoursText} {r.State}");
                return sb.ToString().TrimEnd();
            }

            case "attendance_collect":
                if (CollectAsync is null) return "采集功能未接上界面，请先打开工具的「考勤与采集」页。";
                return await CollectAsync();

            case "hr_process_open":
                return HrBridgeService.BringUpProcessWindow(config).Message;

            case "hr_reconcile":
            {
                var day = A("day", DateTime.Today.ToString("yyyyMMdd"));
                var rec = await HrBridgeService.ReconcileAsync(config, day, ct);
                return rec.Summary + (rec.Missing.Count > 0
                    ? "\n没进台账的工号：" + string.Join("、", rec.Missing)
                    : "");
            }

            case "overtime_list":
            {
                var otCs = ResolveOtCs(config);
                if (string.IsNullOrWhiteSpace(otCs)) return "没配置加班单用的库。";
                var admin = new OvertimeService.OtUser { Login = "mcp", Role = "admin" };
                var rows = await OvertimeService.RowsAsync(otCs, admin, A("status", "all"),
                    A("from_day"), A("to_day"), A("dept_id"), A("keyword"), ct, 100);
                if (rows.Count == 0) return "没有符合条件的加班记录。";
                var types = await OvertimeService.TypesAsync(otCs, ct);
                var sb = new StringBuilder($"最近 {rows.Count} 条加班记录（一人一行）：\n");
                foreach (var r in rows)
                    sb.AppendLine($"{OvertimeService.PrettyDate(r.OtDate)} {OvertimeService.PrettyTime(r.BegTime)} " +
                                  $"{r.EmpName} {r.EmpId} {r.DeptName} {r.Hours:0.##}h " +
                                  $"{OvertimeService.TypeText(r.OtType, types)}×{r.Factor:0.##} " +
                                  $"{OvertimeService.StatusText(r.Status)}");
                return sb.ToString().TrimEnd();
            }

            case "overtime_stats":
            {
                var otCs = ResolveOtCs(config);
                if (string.IsNullOrWhiteSpace(otCs)) return "没配置加班单用的库。";
                var admin = new OvertimeService.OtUser { Login = "mcp", Role = "admin" };
                var rows = await OvertimeService.RowsAsync(otCs, admin, "all", null, null, null, null, ct, 5000);
                var month = DateTime.Today.ToString("yyyyMM");
                var cur = rows.Where(r => r.OtDate.StartsWith(month)).ToList();
                return $"本月 {cur.Count} 条（{cur.Select(r => r.EmpId).Distinct().Count()} 人），" +
                       $"待审 {cur.Count(r => r.Status == "submitted")} 条，" +
                       $"已通过 {cur.Count(r => r.Status == "approved")} 条，" +
                       $"合计 {cur.Where(r => r.Status == "approved").Sum(r => r.Hours):0.##} 小时；" +
                       $"全部待审 {rows.Count(r => r.Status == "submitted")} 条";
            }

            default:
                throw new InvalidOperationException("没有这个工具：" + name);
        }
    }

    // ---------- 加班单网页 ----------

    private void MapOvertime(WebApplication app)
    {
        app.MapGet("/ot", (HttpContext ctx) =>
        {
            if (Config is not { Web.OvertimeEnabled: true })
                return Results.Text("加班单网页未启用（设置 → 接口与网页）。", "text/plain", Encoding.UTF8);
            return Results.Content(LoadHtml("ot.html"), "text/html; charset=utf-8");
        });

        app.MapPost("/ot/api/login", async (HttpContext ctx) =>
        {
            var cs = ResolveOtCs(Config!);
            if (string.IsNullOrWhiteSpace(cs)) return Results.Json(new { error = "没配置数据库" });
            var body = await ReadJsonAsync(ctx);
            var login = body["login"]?.ToString() ?? "";
            var pwd = body["pwd"]?.ToString() ?? "";
            var user = await OvertimeService.LoginAsync(cs, login, pwd, CancellationToken.None);
            if (user is null || !user.Active) return Results.Json(new { error = "账号或密码不对（或已停用）" });

            var sid = Guid.NewGuid().ToString("N");
            lock (_lock) _sessions[sid] = (user, DateTime.Now.AddHours(10));
            ctx.Response.Cookies.Append("ot_sid", sid, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Expires = DateTimeOffset.Now.AddHours(10)
            });
            return Results.Json(Me(user));
        });

        app.MapPost("/ot/api/logout", (HttpContext ctx) =>
        {
            if (ctx.Request.Cookies.TryGetValue("ot_sid", out var sid))
                lock (_lock) _sessions.Remove(sid);
            ctx.Response.Cookies.Delete("ot_sid");
            return Results.Json(new { ok = true });
        });

        app.MapGet("/ot/api/me", (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            return user is null ? Results.Json(new { error = "未登录" }, statusCode: 401) : Results.Json(Me(user));
        });

        app.MapGet("/ot/api/depts", async (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var list = await OvertimeService.DeptsAsync(cs, CancellationToken.None);
            return Results.Json(list.Select(d => new { id = d.DeptId, name = d.DeptName }));
        });

        app.MapGet("/ot/api/employees", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var dept = user.CanReview ? ctx.Request.Query["dept"].ToString() : (user.DeptId ?? "");
            var kw = ctx.Request.Query["kw"].ToString();
            var list = await OvertimeService.EmployeesAsync(cs,
                string.IsNullOrWhiteSpace(dept) ? null : dept,
                string.IsNullOrWhiteSpace(kw) ? null : kw, CancellationToken.None);
            return Results.Json(list.Select(e => new
            {
                id = e.EmpId, name = e.Name, deptId = e.DeptId, dept = e.DeptName,
                state = e.State, stateText = e.StateText
            }));
        });

        // 各部门在职人数：批量录左边按部门挑人
        app.MapGet("/ot/api/emp-depts", async (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var list = await OvertimeService.ActiveByDeptAsync(cs, CancellationToken.None);
            return Results.Json(list.Select(d => new { id = d.DeptId, name = d.DeptName, active = d.Count }));
        });

        // 待审核 + 最早自动通过时间（页面提醒条 / 倒计时）
        app.MapGet("/ot/api/reminders", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var (pending, first, held) = await OvertimeService.PendingAsync(cs, user, CancellationToken.None);
            return Results.Json(new
            {
                pending, held,
                firstAuto = first?.ToString("yyyy-MM-dd HH:mm") ?? "",
                autoDay = Config?.Web.AutoApproveDay ?? 3,
                now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            });
        });

        app.MapGet("/ot/api/types", async (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var list = await OvertimeService.TypesAsync(cs, CancellationToken.None);
            return Results.Json(list.Select(t => new { id = t.Id, name = t.Name, factor = t.Factor }));
        });

        app.MapGet("/ot/api/rows", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var q = ctx.Request.Query;
            var rows = await OvertimeService.RowsAsync(cs, user, q["status"].ToString(),
                q["from"].ToString(), q["to"].ToString(), q["dept"].ToString(), q["kw"].ToString(),
                CancellationToken.None);
            var types = await OvertimeService.TypesAsync(cs, CancellationToken.None);
            return Results.Json(rows.Select(r => new
            {
                r.Id, r.EmpId, r.EmpName, r.DeptId, r.DeptName, r.OtDate, r.BegTime, r.Hours,
                r.OtType, typeText = OvertimeService.TypeText(r.OtType, types), r.Factor, r.Note,
                r.ApproveEmp, r.Status, statusText = OvertimeService.StatusText(r.Status),
                r.CreatedBy, createdAt = r.CreatedAt.ToString("MM-dd HH:mm"), r.ReviewedBy, r.ReviewNote,
                autoApproveAt = r.AutoApproveAt?.ToString("MM-dd HH:mm") ?? "",
                autoHold = r.AutoHold,
                canUnapprove = user.IsAdmin && r.Status == "approved"
            }));
        });

        // 本月总览（不受筛选和标签页影响）
        app.MapGet("/ot/api/stats", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var m = ctx.Request.Query["month"].ToString();
            var (records, people, pending, hours) = await OvertimeService.MonthStatsAsync(cs, user, m, CancellationToken.None);
            return Results.Json(new { records, people, pending, hours });
        });

        app.MapPost("/ot/api/rows", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var b = await ReadJsonAsync(ctx);

            var deptId = user.CanReview ? (b["deptId"]?.ToString() ?? user.DeptId) : user.DeptId;
            var deptName = user.CanReview ? (b["deptName"]?.ToString() ?? user.DeptName) : user.DeptName;
            if (string.IsNullOrWhiteSpace(deptName))
            {
                var depts = await OvertimeService.DeptsAsync(cs, CancellationToken.None);
                deptName = depts.FirstOrDefault(d => d.DeptId == deptId).DeptName ?? "";
            }

            var err = await OvertimeService.SaveRowAsync(cs, user,
                int.TryParse(b["id"]?.ToString(), out var id) ? id : 0,
                b["empId"]?.ToString() ?? "",
                b["empName"]?.ToString() ?? "",
                deptId, deptName,
                b["otDate"]?.ToString() ?? "",
                b["begTime"]?.ToString() ?? "",
                double.TryParse(b["hours"]?.ToString(), out var hrs) ? hrs : 0,
                b["otType"]?.ToString() ?? "A",
                double.TryParse(b["factor"]?.ToString(), out var f) ? f : 1,
                b["note"]?.ToString() ?? "",
                CancellationToken.None);

            return Results.Json(err == "" ? new { ok = true } : new { error = err });
        });

        // 批量：一天一段，多人多行
        app.MapPost("/ot/api/rows/batch", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var b = await ReadJsonAsync(ctx);

            var deptId = user.CanReview ? (b["deptId"]?.ToString() ?? user.DeptId) : user.DeptId;
            var deptName = b["deptName"]?.ToString() ?? user.DeptName;
            if (string.IsNullOrWhiteSpace(deptName))
            {
                var depts = await OvertimeService.DeptsAsync(cs, CancellationToken.None);
                deptName = depts.FirstOrDefault(d => d.DeptId == deptId).DeptName ?? "";
            }

            var people = new List<(string, string, double)>();
            if (b["items"] is JsonArray arr)
                foreach (var it in arr.OfType<JsonObject>())
                    people.Add((it["empId"]?.ToString() ?? "", it["empName"]?.ToString() ?? "",
                        double.TryParse(it["hours"]?.ToString(), out var h) ? h : 0));

            var (added, skipped, ids) = await OvertimeService.SaveBatchAsync(cs, user, deptId, deptName,
                b["otDate"]?.ToString() ?? "", b["begTime"]?.ToString() ?? "18:00",
                b["otType"]?.ToString() ?? "A",
                double.TryParse(b["factor"]?.ToString(), out var bf) ? bf : 1,
                double.TryParse(b["hours"]?.ToString(), out var bh) ? bh : 0,
                b["note"]?.ToString() ?? "", people, CancellationToken.None);

            return Results.Json(new { ok = true, added, skipped, ids });
        });

        // 勾选多条一起提交
        app.MapPost("/ot/api/rows/submit-batch", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var b = await ReadJsonAsync(ctx);
            var ids = new List<int>();
            if (b["ids"] is JsonArray arr)
                foreach (var it in arr)
                    if (int.TryParse(it?.ToString(), out var v)) ids.Add(v);
            var n = await OvertimeService.SubmitManyAsync(cs, user, ids, CancellationToken.None,
                Config?.Web.AutoApproveDay ?? 3);
            return Results.Json(new { ok = true, submitted = n });
        });

        app.MapPost("/ot/api/rows/{id:int}/{action}", async (HttpContext ctx, int id, string action) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var b = await ReadJsonAsync(ctx);
            var err = await OvertimeService.SetStatusAsync(cs, user, id, action,
                b["note"]?.ToString() ?? "", CancellationToken.None, Config?.Web.AutoApproveDay ?? 3);
            return Results.Json(err == "" ? new { ok = true } : new { error = err });
        });

        // 按当前筛选导出（对账用）
        app.MapGet("/ot/api/rows.csv", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.StatusCode(401);
            var cs = ResolveOtCs(Config!);
            var q = ctx.Request.Query;
            var csv = await OvertimeService.ExportCsvAsync(cs, user, q["status"].ToString(),
                q["from"].ToString(), q["to"].ToString(), q["dept"].ToString(), CancellationToken.None);
            return Results.File(new UTF8Encoding(true).GetBytes(csv), "text/csv; charset=utf-8",
                $"加班记录_{DateTime.Now:yyyyMMdd}.csv");
        });

        app.MapGet("/ot/api/users", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            if (!user.IsAdmin) return Results.Json(new { error = "只有管理员能管账号" }, statusCode: 403);
            var cs = ResolveOtCs(Config!);
            var users = await OvertimeService.UsersAsync(cs, CancellationToken.None);
            return Results.Json(users.Select(u => new
            {
                u.Id, u.Login, u.DisplayName, u.DeptId, u.DeptName, u.Role, u.Active
            }));
        });

        app.MapPost("/ot/api/users", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            if (!user.IsAdmin) return Results.Json(new { error = "只有管理员能管账号" }, statusCode: 403);
            var cs = ResolveOtCs(Config!);
            var b = await ReadJsonAsync(ctx);
            var err = await OvertimeService.SaveUserAsync(cs,
                int.TryParse(b["id"]?.ToString(), out var id) ? id : 0,
                b["login"]?.ToString() ?? "",
                b["pwd"]?.ToString() ?? "",
                b["displayName"]?.ToString() ?? "",
                b["deptId"]?.ToString() ?? "",
                b["deptName"]?.ToString() ?? "",
                b["role"]?.ToString() ?? "clerk",
                b["active"] is null || b["active"]!.GetValue<bool>(), CancellationToken.None);
            return Results.Json(err == "" ? new { ok = true } : new { error = err });
        });
    }

    // ---------- 人员信息网页 ----------

    /// <summary>
    /// /emp 人员信息（只读）：在职 / 本月入职 / 本月离职 / 已离职 明细。
    /// 账号跟加班单共用一套（dm_ot_user + 同一个 ot_sid 会话），
    /// 管理员、主管看全部；文员只看自己部门。
    /// </summary>
    private void MapEmployee(WebApplication app)
    {
        static bool On(AppConfig? cfg) => cfg is not { Web.OvertimeEnabled: true };

        app.MapGet("/emp", () =>
        {
            if (On(Config)) return Results.Text("人员信息网页跟着加班单开关走，请先到「设置 → 接口与网页」打开加班单网页。", "text/plain", Encoding.UTF8);
            return Results.Content(LoadHtml("emp.html"), "text/html; charset=utf-8");
        });

        app.MapPost("/emp/api/login", async (HttpContext ctx) =>
        {
            var cs = ResolveOtCs(Config!);
            if (string.IsNullOrWhiteSpace(cs)) return Results.Json(new { error = "没配置数据库" });
            var body = await ReadJsonAsync(ctx);
            var user = await OvertimeService.LoginAsync(cs, body["login"]?.ToString() ?? "",
                body["pwd"]?.ToString() ?? "", CancellationToken.None);
            if (user is null || !user.Active) return Results.Json(new { error = "账号或密码不对（或已停用）" });
            if (!user.CanReview && string.IsNullOrWhiteSpace(user.DeptId))
                return Results.Json(new { error = "这个账号没绑部门，看不了人员信息，请让管理员绑定部门" });

            var sid = Guid.NewGuid().ToString("N");
            lock (_lock) _sessions[sid] = (user, DateTime.Now.AddHours(10));
            ctx.Response.Cookies.Append("ot_sid", sid, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Expires = DateTimeOffset.Now.AddHours(10)
            });
            return Results.Json(Me(user));
        });

        app.MapGet("/emp/api/me", (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            return user is null ? Results.Json(new { error = "未登录" }, statusCode: 401) : Results.Json(Me(user));
        });

        app.MapPost("/emp/api/logout", (HttpContext ctx) =>
        {
            if (ctx.Request.Cookies.TryGetValue("ot_sid", out var sid))
                lock (_lock) _sessions.Remove(sid);
            ctx.Response.Cookies.Delete("ot_sid");
            return Results.Json(new { ok = true });
        });

        // 部门（带在职人数）+ 辅助分组
        app.MapGet("/emp/api/meta", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var depts = await OvertimeService.ActiveByDeptAsync(cs, CancellationToken.None);
            var groups = await GroupShiftService.LoadAsync(cs, CancellationToken.None);
            return Results.Json(new
            {
                depts = depts.Select(d => new { id = d.DeptId, name = d.DeptName, active = d.Count }),
                groups = groups.Select(g => new { id = g.GroupId, name = g.Name, count = g.Count }),
                month = DateTime.Today.ToString("yyyyMM")
            });
        });

        app.MapGet("/emp/api/stats", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var dept = ScopedDept(user, ctx.Request.Query["dept"].ToString());
            var st = await EmployeeService.StatsAsync(cs, ctx.Request.Query["month"].ToString(), dept, CancellationToken.None);
            return Results.Json(new
            {
                st.Month, st.Total, st.Active, st.Probation, st.Contract, st.PartTime, st.LeftTotal,
                st.HireMonth, st.LeaveMonth, st.HirePrev, st.LeavePrev, st.Net,
                byDept = st.ByDept.Select(x => new { name = x.DeptName, count = x.Count }),
                byGroup = st.ByGroup.Select(x => new { name = x.GroupName, count = x.Count }),
                trend = st.Trend.Select(x => new { month = x.Month, hire = x.Hire, leave = x.Leave })
            });
        });

        app.MapGet("/emp/api/rows", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.Json(new { error = "未登录" }, statusCode: 401);
            var cs = ResolveOtCs(Config!);
            var q = ctx.Request.Query;
            var dept = ScopedDept(user, q["dept"].ToString());
            var page = int.TryParse(q["page"].ToString(), out var pg) ? pg : 1;
            var size = int.TryParse(q["size"].ToString(), out var sz) ? sz : 50;
            var (rows, total) = await EmployeeService.RowsAsync(cs, q["tab"].ToString(), dept,
                q["group"].ToString(), q["kw"].ToString(), q["from"].ToString(), q["to"].ToString(),
                q["month"].ToString(), page, size, CancellationToken.None);
            return Results.Json(new
            {
                total, page, size,
                rows = rows.Select(e => new
                {
                    e.EmpId, e.Name, e.SexText, e.DeptName, e.GroupId, e.GroupName, e.State,
                    e.StateText, e.HireText, e.LeaveText, e.YearsText, e.Mobile, e.Card, e.Post, e.EmployType
                })
            });
        });

        app.MapGet("/emp/api/rows.csv", async (HttpContext ctx) =>
        {
            var user = CurrentUser(ctx);
            if (user is null) return Results.StatusCode(401);
            var cs = ResolveOtCs(Config!);
            var q = ctx.Request.Query;
            var dept = ScopedDept(user, q["dept"].ToString());
            var csv = await EmployeeService.ExportCsvAsync(cs, q["tab"].ToString(), dept,
                q["group"].ToString(), q["kw"].ToString(), q["from"].ToString(), q["to"].ToString(),
                q["month"].ToString(), CancellationToken.None);
            var tab = q["tab"].ToString();
            var name = tab switch
            {
                "hire" => "本月入职",
                "leave" => "离职明细",
                "left" => "已离职",
                "all" => "全部人员",
                _ => "在职人员"
            };
            return Results.File(new UTF8Encoding(true).GetBytes(csv), "text/csv; charset=utf-8",
                $"{name}_{DateTime.Now:yyyyMMdd}.csv");
        });
    }

    /// <summary>文员只能看自己部门，别的角色按传进来的部门看。</summary>
    private static string ScopedDept(OvertimeService.OtUser user, string? dept) =>
        user.CanReview ? (dept ?? "") : (user.DeptId ?? "");

    private object Me(OvertimeService.OtUser u) => new
    {
        u.Login, u.DisplayName, u.DeptId, u.DeptName, u.Role,
        u.CanReview, u.IsAdmin,
        roleText = u.Role switch { "admin" => "管理员", "manager" => "主管", _ => "文员" }
    };

    private OvertimeService.OtUser? CurrentUser(HttpContext ctx)
    {
        if (!ctx.Request.Cookies.TryGetValue("ot_sid", out var sid)) return null;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(sid, out var s)) return null;
            if (s.Expire < DateTime.Now)
            {
                _sessions.Remove(sid);
                return null;
            }
            _sessions[sid] = (s.User, DateTime.Now.AddHours(10));
            return s.User;
        }
    }

    private static async Task<JsonObject> ReadJsonAsync(HttpContext ctx)
    {
        try
        {
            var node = await JsonNode.ParseAsync(ctx.Request.Body);
            return node as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static string LoadHtml(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        var res = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(name, StringComparison.OrdinalIgnoreCase));
        if (res is null) return "<h1>页面资源缺失：" + name + "</h1>";
        using var s = asm.GetManifestResourceStream(res)!;
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }
}

