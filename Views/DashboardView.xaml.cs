using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>
/// 仪表盘：一屏看今天。全部只读——设备探活、考勤正本、HR 日台账、MCP 与加班单状态。
/// </summary>
public partial class DashboardView : UserControl
{
    private AppConfig? _config;
    private LogService? _log;
    private WebHostService? _host;
    private bool _busy;

    public DashboardView()
    {
        InitializeComponent();
        ClockText.Text = DateTime.Now.ToString("HH:mm");
    }

    public event Action? SettingsRequested;
    public event Action<string>? NavigateRequested;

    public void Attach(AppConfig config, LogService log, WebHostService host)
    {
        _config = config;
        _log = log;
        _host = host;
    }

    /// <summary>切到仪表盘时调一次。</summary>
    public async Task ActivateAsync()
    {
        if (_config is null || _busy) return;
        await RefreshAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_config is null || _host is null) return;

        _busy = true;
        RefreshButton.IsEnabled = false;
        StatusText.Text = "正在算今天的数…";
        TodayText.Text = DateTime.Today.ToString("yyyy-MM-dd ddd");
        SubTitle.Text = $"目标库：{CurrentTargetName()}  ·  班次 {_config.Attendance.ShiftStart}–{_config.Attendance.ShiftEnd}  ·  宽容 {_config.Attendance.GraceMinutes}′";

        try
        {
            var cs = AttendanceService.ResolveConnectionString(_config);
            var today = DateTime.Today.ToString("yyyyMMdd");
            var from7 = DateTime.Today.AddDays(-6).ToString("yyyyMMdd");

            // ① 设备探活（不写库、不记录）
            var online = await ProbeDevicesAsync();

            // ② 近 7 天 + 今天（一次查询，按日聚合）
            var week = new List<AttendanceService.DaySummaryRow>();
            if (!string.IsNullOrWhiteSpace(cs))
                week = await AttendanceService.DaySummaryAsync(cs, from7, today, _config.Attendance, CancellationToken.None);

            var todayRows = week.Where(r => r.MarkDate == today).ToList();
            var punchToday = todayRows.Sum(r => r.Punches);
            var attendToday = todayRows.Count;

            PunchValue.Text = punchToday.ToString("N0");
            PunchHint.Text = $"{DateTime.Today:MM-dd} 打卡条数";
            AttendValue.Text = attendToday.ToString("N0");
            AttendHint.Text = attendToday == 0 ? "今天还没有打卡" : "人有打卡记录";

            RenderTrend(week, from7, today);

            // ③ 待补台账：跟「处理」面板同一个试算
            var todo = new List<TodoItem>();
            if (!string.IsNullOrWhiteSpace(cs))
            {
                try
                {
                    // 今天没到 20:00 不判缺勤，否则中午一看全是「人还没进台账」
                    var plan = await HrProcessService.PreviewAsync(_config, today, false, CancellationToken.None,
                        includeAbsent: true, finalize: HrProcessService.IsFinalized(today));
                    var pending = plan.ToWrite;
                    var diff = plan.Compared;
                    LedgerValue.Text = pending.ToString("N0");
                    LedgerHint.Text = pending == 0
                        ? "HR 台账已齐"
                        : (plan.Finalized ? "人还没进 timer_list" : "打卡了但台账里还没有（今天未结账，先不判缺勤）");
                    LedgerDot.Fill = (Brush)FindResource(pending == 0 ? "Success" : "Warn");
                    if (pending > 0)
                        todo.Add(new TodoItem("Warn", $"{pending} 人有打卡但没进 HR 日台账，点「处理」可以后台补上"));
                    if (diff > 0)
                        todo.Add(new TodoItem("Accent", $"{diff} 人的工时和 HR 已有值不一样（缺卡、跨段打卡这类），处理面板里能看到明细"));
                }
                catch (Exception ex)
                {
                    LedgerValue.Text = "—";
                    LedgerHint.Text = "试算失败";
                    _log?.Write("[仪表盘] 待补台账试算失败：" + ex.Message);
                    todo.Add(new TodoItem("Danger", "台账试算失败：" + ex.Message));
                }
            }
            else
            {
                LedgerValue.Text = "—";
                LedgerHint.Text = "没配数据库";
                todo.Add(new TodoItem("Danger", "还没配考勤库：设置 → 考勤与采集 → 打卡明细用这个库"));
            }

            var bad = todayRows.Count(r => r.Abnormal);
            if (bad > 0)
                todo.Add(new TodoItem("Warn", $"今天 {bad} 条异常（迟到 / 早退 / 缺卡），在「考勤与采集 → 考勤汇总」里按异常过滤"));
            if (online.Total - online.On > 0)
                todo.Add(new TodoItem("Danger", $"{online.Total - online.On} 台考勤机探活失败，检查网线和 IP"));

            // ④ 服务与加班单
            RefreshService(cs, todo);

            if (todo.Count == 1 && todo[0].Level == "Success")
                todo.Clear();
            TodoList.ItemsSource = todo.Select(t => new
            {
                Text = t.Text,
                DotBrush = (Brush)FindResource(t.Level),
                TextBrush = (Brush)FindResource(t.Level == "Success" ? "TextSoft" : "Text")
            }).ToList();
            TodoText.Text = todo.Count == 0 ? "都挺好" : $"{todo.Count} 条";

            StatusText.Text = $"{DateTime.Now:HH:mm:ss} 已刷新 · 近 7 天打卡 {week.Sum(r => r.Punches):N0} 条";
            FootDot.Fill = (Brush)FindResource("Success");
        }
        catch (Exception ex)
        {
            StatusText.Text = "刷新失败：" + ex.Message;
            FootDot.Fill = (Brush)FindResource("Danger");
            _log?.Write("[仪表盘] 刷新失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = true;
            ClockText.Text = DateTime.Now.ToString("HH:mm");
        }
    }

    private async Task<(int On, int Total)> ProbeDevicesAsync()
    {
        var devices = _config!.Attendance.Devices;
        DeviceValue.Text = "—";
        DeviceHint.Text = "正在探活…";
        if (devices.Count == 0)
        {
            DeviceValue.Text = "0/0";
            DeviceHint.Text = "设备清单是空的";
            return (0, 0);
        }

        try
        {
            var probes = await AttendanceService.ProbeAsync(devices, _config.Attendance.ProbeTimeoutMs, CancellationToken.None);
            var on = probes.Count(p => p.Online);
            DeviceValue.Text = $"{on}/{probes.Count}";
            DeviceHint.Text = on == probes.Count ? "全部在线" : $"{probes.Count - on} 台不通";
            DeviceDot.Fill = (Brush)FindResource(on == probes.Count ? "Success" : "Danger");
            return (on, probes.Count);
        }
        catch (Exception ex)
        {
            DeviceValue.Text = "—";
            DeviceHint.Text = "探活失败";
            _log?.Write("[仪表盘] 设备探活失败：" + ex.Message);
            return (0, devices.Count);
        }
    }

    private void RenderTrend(List<AttendanceService.DaySummaryRow> week, string from7, string today)
    {
        var bars = new List<object>();
        var max = 1;
        var counts = new List<(string Day, int Count)>();

        for (var i = 6; i >= 0; i--)
        {
            var d = DateTime.Today.AddDays(-i);
            var key = d.ToString("yyyyMMdd");
            var c = week.Where(r => r.MarkDate == key).Sum(r => r.Punches);
            counts.Add((d.ToString("MM-dd"), c));
            if (c > max) max = c;
        }

        var total = counts.Sum(c => c.Count);
        WeekTotalText.Text = $"合计 {total:N0} 条 · 最高 {max:N0}/天";
        var todayKey = DateTime.Today.ToString("MM-dd");

        foreach (var (day, count) in counts)
        {
            var h = count == 0 ? 3 : 8 + (int)Math.Round(96.0 * count / max);
            bars.Add(new
            {
                Label = day,
                Value = count == 0 ? "—" : count.ToString("N0"),
                BarHeight = (double)h,
                BarBrush = (Brush)FindResource(day == todayKey ? "Accent" : "AccentSoft")
            });
        }

        TrendList.ItemsSource = bars;
        _ = from7;
        _ = today;
    }

    private void RefreshService(string cs, List<TodoItem> todo)
    {
        var w = _config!.Web;
        var running = _host?.Running == true;
        var ip = WebHostService.LocalIp();
        var port = running ? _host!.Port : w.Port;

        ServicePillText.Text = running ? "运行中" : "未启动";
        ServicePillText.Foreground = (Brush)FindResource(running ? "Success" : "TextMuted");
        ServicePill.Background = (Brush)FindResource(running ? "SuccessSoft" : "CardBg");

        McpUrlText.Text = w.McpEnabled ? $"http://{ip}:{port}/mcp" : "已关闭";
        OtUrlText.Text = w.OvertimeEnabled ? $"http://{ip}:{port}/ot" : "已关闭";
        var tokens = w.ActiveTokens();
        TokenText.Text = tokens.Count == 0 ? "不校验（谁都能调）" : $"{tokens.Count} 个令牌已启用";
        TokenText.Foreground = (Brush)FindResource(tokens.Count == 0 ? "Warn" : "TextSoft");

        var calls = _host?.CallCount ?? 0;
        var last = _host?.RecentCalls(1).FirstOrDefault();
        CallText.Text = calls == 0
            ? "还没有智能体调用"
            : $"{calls:N0} 次" + (last is null ? "" : $" · 最近 {last.At:HH:mm} {last.Tool}");

        if (!running && w.Enabled)
            todo.Add(new TodoItem("Danger", "服务没在跑：MCP 和加班单网页都打不开，去「服务与网页」点启动"));
        if (tokens.Count == 0 && w.McpEnabled)
            todo.Add(new TodoItem("Warn", "MCP 没设令牌，局域网里谁都能调：服务与网页 → 访问令牌 → 新建"));

        OtStatText.Text = "—";
        if (!w.OvertimeEnabled)
        {
            OtStatText.Text = "网页已关闭";
            return;
        }
        if (string.IsNullOrWhiteSpace(cs))
        {
            OtStatText.Text = "没配数据库";
            return;
        }

        _ = LoadOtStatsAsync(cs, todo);
    }

    private async Task LoadOtStatsAsync(string cs, List<TodoItem> todo)
    {
        try
        {
            var admin = new OvertimeService.OtUser { Login = "dash", Role = "admin" };
            var rows = await OvertimeService.RowsAsync(cs, admin, "all", null, null, null, null,
                CancellationToken.None, 3000);
            var month = DateTime.Today.ToString("yyyyMM");
            var cur = rows.Count(r => r.OtDate.StartsWith(month));
            var pending = rows.Count(r => r.Status == "submitted");
            OtStatText.Text = $"本月 {cur} 条" + (pending > 0 ? $" · 待审 {pending}" : " · 无待审");
            if (pending > 0)
                todo.Add(new TodoItem("Accent", $"有 {pending} 条加班记录等审核：打开加班单网页 → 待审核"));
        }
        catch (Exception ex)
        {
            OtStatText.Text = "读取失败";
            _log?.Write("[仪表盘] 加班单统计失败：" + ex.Message);
        }
    }

    private string CurrentTargetName()
    {
        var t = _config?.Targets.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.ConnectionString));
        return t?.Name ?? "（未配置）";
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();
    private void GoAttendance_Click(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke("attendance");
    private void GoService_Click(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke("service");
    private void GoMaintain_Click(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke("maintain");

    private void OpenOt_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null || _host is null) return;
        if (!_host.Running)
        {
            MessageBox.Show("服务还没启动。去「服务与网页」点「启动服务」后再打开。", "加班单网页",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo($"{_host.BaseUrl}/ot") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打不开浏览器：" + ex.Message, "加班单网页", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private sealed record TodoItem(string Level, string Text);
}
