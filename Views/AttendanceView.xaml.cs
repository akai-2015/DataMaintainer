using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>考勤与采集页：设备探活、打卡明细、检测/采集记录。</summary>
public partial class AttendanceView : UserControl
{
    private AppConfig? _config;
    private LogService? _log;

    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMinutes(1) };
    private int _minutes;
    private bool _busy;
    private bool _loadedOnce;
    private List<AttendanceService.PunchRow> _punches = new();

    public AttendanceView()
    {
        InitializeComponent();
        DayPicker.SelectedDate = DateTime.Today;
        _tick.Tick += async (_, _) => await TickAsync();
    }

    /// <summary>由主窗口注入配置与日志（只做一次）。</summary>
    public void Attach(AppConfig config, LogService log)
    {
        _config = config;
        _log = log;
        LoadRuns();
    }

    /// <summary>切到本页时调用。</summary>
    public async Task ActivateAsync()
    {
        if (_config is null) return;
        AutoCheck.IsChecked = _config.Attendance.AutoRefresh;
        if (!_loadedOnce)
        {
            _loadedOnce = true;
            await ProbeAsync(record: false);
            await LoadStatsAsync();
            await LoadPunchesAsync();
        }
        ApplyTimer();
    }

    private async Task LoadStatsAsync()
    {
        if (_config is null) return;
        var cs = AttendanceService.ResolveConnectionString(_config);
        if (string.IsNullOrWhiteSpace(cs))
        {
            WeekValue.Text = "—";
            TodayHint.Text = "未配置数据库";
            return;
        }
        try
        {
            var stats = await AttendanceService.StatsAsync(cs, CancellationToken.None);
            WeekValue.Text = stats.Week.ToString("N0");
            TodayHint.Text = $"今日 {stats.Today:N0} 条 · 最新 {FormatDay(stats.LastDate)}";
        }
        catch (Exception ex)
        {
            WeekValue.Text = "—";
            TodayHint.Text = "读取失败：" + ex.Message;
        }
    }

    /// <summary>离开本页时调用：定时停掉，避免页面没显示还在打设备。</summary>
    public void Deactivate()
    {
        _tick.Stop();
        ScheduleText.Text = "定时未启动";
    }

    private void ApplyTimer()
    {
        if (_config is not null && AutoCheck.IsChecked == true)
        {
            _tick.Start();
            ScheduleText.Text = $"自动：每 {_config.Attendance.ProbeMinutes} 分钟检测 / 每 {_config.Attendance.PullMinutes} 分钟采集";
        }
        else
        {
            _tick.Stop();
            ScheduleText.Text = "定时未启动";
        }
    }

    private async Task TickAsync()
    {
        if (_config is null || _busy) return;
        _minutes++;
        if (_minutes % Math.Max(1, _config.Attendance.ProbeMinutes) == 0)
            await ProbeAsync(record: true);
        if (_minutes % Math.Max(1, _config.Attendance.PullMinutes) == 0)
            await CollectAsync(auto: true);
    }

    private void AutoCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_config is not null)
        {
            _config.Attendance.AutoRefresh = AutoCheck.IsChecked == true;
            try { ConfigService.Save(_config); } catch { /* 保存失败不影响本页使用 */ }
        }
        ApplyTimer();
    }

    private async void Probe_Click(object sender, RoutedEventArgs e) => await ProbeAsync(record: true);

    private async void Collect_Click(object sender, RoutedEventArgs e) => await CollectAsync(auto: false);

    private async void RefreshPunches_Click(object sender, RoutedEventArgs e) => await LoadPunchesAsync();

    private async void DayPicker_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _config is not null) await LoadPunchesAsync();
    }

    // ---------- 探活 ----------

    private async Task ProbeAsync(bool record)
    {
        if (_config is null || _busy) return;
        _busy = true;
        SetBusyUi("正在检测设备…");
        try
        {
            var devices = _config.Attendance.Devices;
            var result = await AttendanceService.ProbeAsync(devices, _config.Attendance.ProbeTimeoutMs, CancellationToken.None);
            ApplyDevices(result);
            var online = result.Count(x => x.Online);

            OnlineValue.Text = $"{online}/{result.Count}";
            OnlineHint.Text = online == result.Count
                ? "全部在线 · TCP 4370"
                : $"{result.Count - online} 台离线：" + string.Join("、", result.Where(x => !x.Online).Select(x => x.Name));
            ProbeValue.Text = DateTime.Now.ToString("HH:mm:ss");

            if (record)
            {
                var run = new AttendanceService.RunRow
                {
                    At = DateTime.Now.ToString("MM-dd HH:mm:ss"),
                    Kind = "检测",
                    Total = result.Count,
                    Online = online,
                    Rows = 0,
                    Ok = online == result.Count,
                    Message = $"在线 {online}/{result.Count}"
                };
                AttendanceService.AppendRun(run);
                LoadRuns();
                PushStatus($"检测完成：{online}/{result.Count} 台在线");
                _log?.Write($"[考勤] 设备检测：在线 {online}/{result.Count}" +
                            (online == result.Count ? "" : "，离线：" + string.Join("、", result.Where(x => !x.Online).Select(x => $"{x.Name}({x.Ip})"))));
            }
            else
            {
                PushStatus($"检测完成：{online}/{result.Count} 台在线");
            }
        }
        catch (Exception ex)
        {
            PushStatus("检测失败：" + ex.Message);
            _log?.Write("[考勤] 设备检测失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            SetBusyUi(null);
        }
    }

    // ---------- 采集（探活 + 核对打卡正本） ----------

    private async Task CollectAsync(bool auto)
    {
        if (_config is null || _busy) return;
        var cs = AttendanceService.ResolveConnectionString(_config);
        if (string.IsNullOrWhiteSpace(cs))
        {
            PushStatus("还没配数据库：请到「设置…」填业务库（SQL Server）的连接串，或在本页右上角自动定时里配置。");
            return;
        }

        _busy = true;
        SetBusyUi("正在采集…");
        try
        {
            var devices = _config.Attendance.Devices;
            var probe = await AttendanceService.ProbeAsync(devices, _config.Attendance.ProbeTimeoutMs, CancellationToken.None);
            ApplyDevices(probe);
            var online = probe.Count(x => x.Online);

            var stats = await AttendanceService.StatsAsync(cs, CancellationToken.None);
            WeekValue.Text = stats.Week.ToString("N0");
            TodayHint.Text = $"今日 {stats.Today:N0} 条 · 最新 {FormatDay(stats.LastDate)}";

            var message = $"在线 {online}/{probe.Count}；打卡正本近 7 天 {stats.Week:N0} 条，无需搬运";
            var run = new AttendanceService.RunRow
            {
                At = DateTime.Now.ToString("MM-dd HH:mm:ss"),
                Kind = auto ? "采集(自动)" : "采集",
                Total = probe.Count,
                Online = online,
                Rows = 0,
                Ok = online > 0,
                Message = message
            };
            AttendanceService.AppendRun(run);
            LoadRuns();

            RunValue.Text = string.IsNullOrWhiteSpace(stats.LastDate) ? "—" : FormatDay(stats.LastDate);
            RunHint.Text = message;

            await LoadPunchesAsync();
            PushStatus("采集完成：" + message);
            _log?.Write($"[考勤] 采集完成：{message}");
        }
        catch (Exception ex)
        {
            PushStatus("采集失败：" + ex.Message);
            _log?.Write("[考勤] 采集失败：" + ex.Message);
            AttendanceService.AppendRun(new AttendanceService.RunRow
            {
                At = DateTime.Now.ToString("MM-dd HH:mm:ss"),
                Kind = "采集",
                Ok = false,
                Message = ex.Message.Length > 80 ? ex.Message[..80] : ex.Message
            });
            LoadRuns();
        }
        finally
        {
            _busy = false;
            SetBusyUi(null);
        }
    }

    // ---------- 打卡明细 ----------

    private async Task LoadPunchesAsync()
    {
        if (_config is null) return;
        var cs = AttendanceService.ResolveConnectionString(_config);
        if (string.IsNullOrWhiteSpace(cs))
        {
            PunchCountText.Text = "未配置数据库";
            return;
        }

        var day = (DayPicker.SelectedDate ?? DateTime.Today).ToString("yyyyMMdd");
        try
        {
            var rows = await AttendanceService.PunchesAsync(cs, day, CancellationToken.None);
            _punches = rows;
            PunchGrid.ItemsSource = rows
                .Select(r => new
                {
                    r.EmpId,
                    r.Card,
                    Name = string.IsNullOrWhiteSpace(r.Name) ? "未匹配" : r.Name,
                    r.Dept,
                    r.Day,
                    r.Clock,
                    DeviceName = AttendanceService.SourceName(_config!, r.SourceId)
                })
                .ToList();
            PunchCountText.Text = rows.Count == 0
                ? $"{FormatDay(day)} 没有打卡数据"
                : $"{FormatDay(day)} 共 {rows.Count:N0} 条（最多显示 500 条）";
        }
        catch (Exception ex)
        {
            PunchCountText.Text = "读取失败：" + ex.Message;
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_punches.Count == 0)
        {
            MessageBox.Show("当前没有打卡数据可导出。", "导出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出打卡明细",
            FileName = $"打卡明细_{(DayPicker.SelectedDate ?? DateTime.Today):yyyyMMdd}.csv",
            Filter = "CSV 文件 (*.csv)|*.csv"
        };
        if (dlg.ShowDialog() != true) return;

        var sb = new StringBuilder();
        sb.AppendLine("工号,卡号,姓名,部门,日期,打卡时刻,设备");
        foreach (var r in _punches)
        {
            sb.AppendLine(string.Join(",",
                Csv(r.EmpId), Csv(r.Card), Csv(r.Name), Csv(r.Dept), r.Day, r.Clock,
                Csv(_config is null ? r.SourceId : AttendanceService.SourceName(_config, r.SourceId))));
        }
        try
        {
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            PushStatus($"已导出 {_punches.Count} 条 → {dlg.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "导出", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string Csv(string s) => s.Contains(',') || s.Contains('"')
        ? "\"" + s.Replace("\"", "\"\"") + "\""
        : s;

    // ---------- 界面辅助 ----------

    private void ApplyDevices(List<AttendanceService.ProbeRow> rows)
    {
        DeviceList.ItemsSource = rows.Select(r => new
        {
            Title = $"{r.Name}  {r.Ip}:4370",
            Detail = r.Online
                ? $"{r.Location} · 在线 {r.Ms}ms · 源编号 {r.SourceId}"
                : $"{r.Location} · 离线：{r.Error}",
            State = r.Online ? "在线" : "离线",
            BadgeBg = r.Online ? new SolidColorBrush(Color.FromRgb(0xE7, 0xF7, 0xEE)) : new SolidColorBrush(Color.FromRgb(0xFD, 0xEC, 0xEA)),
            BadgeFg = r.Online ? new SolidColorBrush(Color.FromRgb(0x0E, 0x7A, 0x4B)) : new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B))
        }).ToList();

        DeviceCountText.Text = $"共 {rows.Count} 台 · 每 {_config?.Attendance.ProbeMinutes ?? 5} 分钟检测";
    }

    private void LoadRuns()
    {
        var runs = AttendanceService.LoadRuns();
        RunGrid.ItemsSource = runs.Take(20).Select(r => new
        {
            r.At,
            r.Kind,
            OnlineText = r.Total > 0 ? $"{r.Online}/{r.Total}" : "—",
            RowsText = r.Rows > 0 ? r.Rows.ToString() : "—",
            ResultText = (r.Ok ? "成功 · " : "失败 · ") + r.Message
        }).ToList();

        var last = runs.FirstOrDefault(r => r.Kind.StartsWith("采集"));
        if (last is not null)
        {
            RunValue.Text = last.At.Length >= 5 ? last.At[^8..] : last.At;
            RunHint.Text = last.Message;
        }
    }

    private void SetBusyUi(string? status)
    {
        if (status is not null) PushStatus(status);
        Cursor = status is null ? null : System.Windows.Input.Cursors.Wait;
    }

    private void PushStatus(string text) => StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {text}";

    private static string FormatDay(string yyyymmdd) =>
        yyyymmdd.Length == 8 ? $"{yyyymmdd[..4]}-{yyyymmdd.Substring(4, 2)}-{yyyymmdd.Substring(6, 2)}" : (yyyymmdd == "" ? "—" : yyyymmdd);
}
