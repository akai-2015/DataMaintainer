using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>考勤与采集页：设备探活、打卡明细、检测/采集记录。定时由主窗口统一驱动。</summary>
public partial class AttendanceView : UserControl
{
    private AppConfig? _config;
    private LogService? _log;
    private bool _busy;
    private bool _loadedOnce;
    private List<AttendanceService.PunchRow> _punches = new();

    public AttendanceView()
    {
        InitializeComponent();
        DayPicker.SelectedDate = DateTime.Today;
    }

    /// <summary>用户在这里改「定时采集」时通知主窗口重新排期。</summary>
    public event Action? ScheduleChanged;

    /// <summary>由主窗口注入配置与日志（只做一次）。</summary>
    public void Attach(AppConfig config, LogService log)
    {
        _config = config;
        _log = log;
        LoadRuns();
        RefreshScheduleHint();
    }

    /// <summary>切到本页时调用：首次进来拉一次数据。</summary>
    public async Task ActivateAsync()
    {
        if (_config is null) return;
        RefreshScheduleHint();

        if (!_loadedOnce)
        {
            _loadedOnce = true;
            await ProbeAsync(record: false);
            await LoadStatsAsync();
            await LoadPunchesAsync();
        }
    }

    /// <summary>主窗口的全局定时跑完后回调：本页可见就刷新一遍。</summary>
    public void OnExternalRun(string kind, string status)
    {
        LoadRuns();
        if (IsVisible)
        {
            PushStatus(status);
            if (kind == "采集") _ = RefreshAllAsync();
        }
    }

    private async Task RefreshAllAsync()
    {
        await LoadStatsAsync();
        await LoadPunchesAsync();
        RefreshScheduleHint();
    }

    private void RefreshScheduleHint()
    {
        if (_config is null) return;
        var a = _config.Attendance;
        AutoCheck.IsChecked = a.AutoRefresh;
        ProbeHint.Text = $"检测间隔 {a.ProbeMinutes} 分钟";
        ScheduleText.Text = a.AutoRefresh
            ? $"定时任务：检测 {a.ProbeMinutes}′ / 采集 {a.PullMinutes}′"
            : "定时未启用";
        ScheduleText.Foreground = (Brush)FindResource(a.AutoRefresh ? "Success" : "TextMuted");
    }

    private void AutoCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        var on = AutoCheck.IsChecked == true;
        _config.Attendance.AutoRefresh = on;
        try
        {
            ConfigService.Save(_config);
        }
        catch (Exception ex)
        {
            PushStatus("定时设置没存进配置：" + ex.Message);
        }

        RefreshScheduleHint();
        ScheduleChanged?.Invoke();
        PushStatus(on ? "已开启定时采集，切到其他页面也会照常执行" : "已关闭定时采集");
    }

    private async void Probe_Click(object sender, RoutedEventArgs e) => await ProbeAsync(record: true);

    private async void Collect_Click(object sender, RoutedEventArgs e) => await CollectAsync();

    private async void RefreshPunches_Click(object sender, RoutedEventArgs e) => await LoadPunchesAsync();

    private async void DayPicker_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _config is not null) await LoadPunchesAsync();
    }

    // ---------- 检测 ----------

    private async Task ProbeAsync(bool record)
    {
        if (_config is null || _busy) return;
        _busy = true;
        SetBusyUi("正在检测设备…");
        try
        {
            var outcome = await AttendanceService.ProbeOnceAsync(_config, record, CancellationToken.None);
            ApplyProbes(outcome.Probes);

            var online = outcome.Probes.Count(x => x.Online);
            OnlineValue.Text = $"{online}/{outcome.Probes.Count}";
            OnlineHint.Text = online == outcome.Probes.Count
                ? "全部在线 · TCP 4370"
                : $"{outcome.Probes.Count - online} 台离线";
            ProbeValue.Text = DateTime.Now.ToString("HH:mm:ss");

            if (record) LoadRuns();
            PushStatus("检测完成：" + outcome.Run.Message);
            if (record)
                _log?.Write("[考勤] 设备检测：" + outcome.Run.Message);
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

    // ---------- 采集 ----------

    private async Task CollectAsync()
    {
        if (_config is null || _busy) return;
        _busy = true;
        SetBusyUi("正在采集…");
        try
        {
            var outcome = await AttendanceService.CollectOnceAsync(_config, "采集", CancellationToken.None);
            ApplyProbes(outcome.Probes);
            if (outcome.Probes.Count > 0)
            {
                var online = outcome.Probes.Count(x => x.Online);
                OnlineValue.Text = $"{online}/{outcome.Probes.Count}";
                OnlineHint.Text = online == outcome.Probes.Count
                    ? "全部在线 · TCP 4370"
                    : $"{outcome.Probes.Count - online} 台离线";
                ProbeValue.Text = DateTime.Now.ToString("HH:mm:ss");
            }

            if (outcome.DbOk)
            {
                WeekValue.Text = outcome.Week.ToString("N0");
                TodayHint.Text = $"今日 {outcome.Today:N0} 条 · 最新 {FormatDay(outcome.LastDate)}";
                RunValue.Text = string.IsNullOrWhiteSpace(outcome.LastDate) ? "—" : FormatDay(outcome.LastDate);
            }
            else
            {
                WeekValue.Text = "—";
                TodayHint.Text = "读取失败：" + outcome.DbError;
            }

            RunHint.Text = outcome.Run.Message;
            LoadRuns();
            await LoadPunchesAsync();

            PushStatus("采集完成：" + outcome.Run.Message);
            _log?.Write("[考勤] 采集完成：" + outcome.Run.Message);
        }
        catch (Exception ex)
        {
            PushStatus("采集失败：" + ex.Message);
            _log?.Write("[考勤] 采集失败：" + ex.Message);
            LoadRuns();
        }
        finally
        {
            _busy = false;
            SetBusyUi(null);
        }
    }

    // ---------- 打卡明细 ----------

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
                : $"{FormatDay(day)} · 共 {rows.Count:N0} 条（最多显示 500 条）";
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

    private void ApplyProbes(List<AttendanceService.ProbeRow> rows)
    {
        DeviceList.ItemsSource = rows.Select(r => new
        {
            Title = r.Name,
            Detail = r.Online
                ? $"{r.Ip}:4370 · {r.Location} · {r.Ms}ms · 源 {r.SourceId}"
                : $"{r.Ip}:4370 · {r.Location} · {r.Error}",
            State = r.Online ? "在线" : "离线",
            DotBrush = new SolidColorBrush(r.Online ? Color.FromRgb(0x0E, 0x9F, 0x6E) : Color.FromRgb(0xDC, 0x26, 0x26)),
            BadgeBg = (Brush)FindResource(r.Online ? "SuccessSoft" : "DangerSoft"),
            BadgeFg = (Brush)FindResource(r.Online ? "Success" : "Danger")
        }).ToList();

        DeviceCountText.Text = rows.Count == 0
            ? "未配置设备"
            : $"共 {rows.Count} 台 · 在线 {rows.Count(x => x.Online)}";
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
            ResultText = (r.Ok ? "" : "失败 · ") + r.Message
        }).ToList();

        var last = runs.FirstOrDefault(r => r.Kind.StartsWith("采集"));
        if (last is not null)
        {
            RunValue.Text = last.At.Length >= 8 ? last.At[^8..] : last.At;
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
        yyyymmdd.Length == 8
            ? $"{yyyymmdd[..4]}-{yyyymmdd.Substring(4, 2)}-{yyyymmdd.Substring(6, 2)}"
            : (yyyymmdd == "" ? "—" : yyyymmdd);
}
