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
    private List<AttendanceService.DaySummaryRow> _summary = new();
    private bool _summaryMode;
    private bool _ledgerMode;
    private bool _badOnly;
    private bool _suppressRangeReload;

    public AttendanceView()
    {
        InitializeComponent();
        DayPicker.SelectedDate = DateTime.Today;
        FromPicker.SelectedDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        ToPicker.SelectedDate = DateTime.Today;
        ApplyTabVisual();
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
            await ReloadCurrentAsync();
        }
    }

    /// <summary>主窗口的全局定时跑完后回调：本页可见就刷新一遍，采集完成则顺手做一次处理。</summary>
    public void OnExternalRun(string kind, string status)
    {
        LoadRuns();
        if (IsVisible) PushStatus(status);
        if (kind == "采集") _ = ScheduledProcessAsync();
        if (kind == "日账" && _ledgerMode) _ = LoadLedgerAsync();
    }

    private async Task ScheduledProcessAsync()
    {
        await LoadStatsAsync();
        await AutoProcessAsync("定时采集");
        RefreshScheduleHint();
    }

    private async Task RefreshAllAsync()
    {
        await LoadStatsAsync();
        await ReloadCurrentAsync();
        RefreshScheduleHint();
    }

    private void RefreshScheduleHint()
    {
        if (_config is null) return;
        var a = _config.Attendance;
        AutoCheck.IsChecked = a.AutoRefresh;
        ProbeHint.Text = $"检测间隔 {a.ProbeMinutes} 分钟";
        var times = CollectSchedule.Normalize(a.CollectTimes);
        if (a.AutoRefresh)
        {
            var next = CollectSchedule.Next(DateTime.Now, times);
            ScheduleText.Text = $"定时采集：每日 {times.Count} 次 · 下次 {next:HH:mm}";
            ScheduleText.ToolTip = $"采集时间点：{CollectSchedule.Describe(times)}\n在「设置 → 考勤与采集」里改";
        }
        else
        {
            ScheduleText.Text = "定时未启用";
            ScheduleText.ToolTip = null;
        }
        if (a.AutoProcess)
            ScheduleText.Text += $"  ·  采集后处理 {Math.Clamp(a.ProcessDays, 1, 31)} 天";
        ScheduleText.Foreground = (Brush)FindResource(a.AutoRefresh ? "Success" : "TextMuted");

        var on = AttendanceService.ParseClock(a.ShiftStart, 8 * 60);
        var off = AttendanceService.ParseClock(a.ShiftEnd, 17 * 60 + 30);
        ShiftHint.Text = $"班次 {Clock(on)}–{Clock(off)} · 宽容 {a.GraceMinutes}′";
        SummaryGrid.ToolTip = $"按「人 + 日」汇总：首次/末次打卡、工时、迟到早退；班次与宽容分钟在「设置 → 考勤与采集」里改";
    }

    private static string Clock(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";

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

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadCurrentAsync();

    private async void DayPicker_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _config is null) return;
        if (_ledgerMode) await LoadLedgerAsync();
        else if (!_summaryMode) await LoadPunchesAsync();
    }

    private async void RangePicker_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRangeReload) return;
        if (IsLoaded && _config is not null && _summaryMode) await LoadSummaryAsync();
    }

    private async void TabPunch_Click(object sender, RoutedEventArgs e)
    {
        if (!_summaryMode && !_ledgerMode) return;
        _summaryMode = false;
        _ledgerMode = false;
        ApplyTabVisual();
        await LoadPunchesAsync();
    }

    private async void TabSummary_Click(object sender, RoutedEventArgs e)
    {
        if (_summaryMode) return;
        _summaryMode = true;
        _ledgerMode = false;
        ApplyTabVisual();
        await LoadSummaryAsync();
    }

    private async void TabLedger_Click(object sender, RoutedEventArgs e)
    {
        if (_ledgerMode) return;
        _ledgerMode = true;
        _summaryMode = false;
        ApplyTabVisual();
        await LoadLedgerAsync();
    }

    private void ApplyTabVisual()
    {
        PunchBar.Visibility = _summaryMode ? Visibility.Collapsed : Visibility.Visible;
        SummaryBar.Visibility = _summaryMode ? Visibility.Visible : Visibility.Collapsed;
        PunchGrid.Visibility = _summaryMode || _ledgerMode ? Visibility.Collapsed : Visibility.Visible;
        SummaryGrid.Visibility = _summaryMode ? Visibility.Visible : Visibility.Collapsed;
        LedgerGrid.Visibility = _ledgerMode ? Visibility.Visible : Visibility.Collapsed;
        FilterBadOnlyButton.Visibility = _summaryMode ? Visibility.Visible : Visibility.Collapsed;
        Legend.Visibility = _summaryMode ? Visibility.Visible : Visibility.Collapsed;
        LedgerHint.Visibility = _ledgerMode ? Visibility.Visible : Visibility.Collapsed;

        // 左侧菜单栏：选中的一条挂 Tag=on（模板里画蓝色左条 + 浅蓝底）
        RailPunch.Tag = _summaryMode || _ledgerMode ? null : "on";
        RailSummary.Tag = _summaryMode ? "on" : null;
        RailLedger.Tag = _ledgerMode ? "on" : null;
        RailPunchTitle.FontWeight = _summaryMode || _ledgerMode ? FontWeights.Normal : FontWeights.SemiBold;
        RailSummaryTitle.FontWeight = _summaryMode ? FontWeights.SemiBold : FontWeights.Normal;
        RailLedgerTitle.FontWeight = _ledgerMode ? FontWeights.SemiBold : FontWeights.Normal;
        RailPunch.Foreground = (Brush)FindResource(_summaryMode || _ledgerMode ? "TextSoft" : "Accent");
        RailSummary.Foreground = (Brush)FindResource(_summaryMode ? "Accent" : "TextSoft");
        RailLedger.Foreground = (Brush)FindResource(_ledgerMode ? "Accent" : "TextSoft");

        FilterBadOnlyButton.Content = _badOnly ? "显示全部" : "只看异常";
    }

    private void FilterBadOnly_Click(object sender, RoutedEventArgs e)
    {
        _badOnly = !_badOnly;
        ApplyTabVisual();
        RenderSummary();
    }

    private async Task ReloadCurrentAsync()
    {
        if (_summaryMode) await LoadSummaryAsync();
        else if (_ledgerMode) await LoadLedgerAsync();
        else await LoadPunchesAsync();
    }

    public sealed class LedgerVm
    {
        public string EmpId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Dept { get; init; } = "";
        public string On1 { get; init; } = "";
        public string Off1 { get; init; } = "";
        public string On2 { get; init; } = "";
        public string Off2 { get; init; } = "";
        public string TotalText { get; init; } = "";
        public string LateText { get; init; } = "";
        public string EarlyText { get; init; } = "";
        public string AbsentText { get; init; } = "";
        public string Result { get; init; } = "";
        public string ResultText { get; init; } = "";
        public string ByText { get; init; } = "";
    }

    /// <summary>日账页：HR 的 timer_list 里这天落了多少人、缺勤多少、是本工具补的还是 HR 处理的。</summary>
    private async Task LoadLedgerAsync()
    {
        if (_config is null) return;
        var pick = DayPicker.SelectedDate ?? DateTime.Today;
        var day = pick.ToString("yyyyMMdd");
        try
        {
            var rows = await HrProcessService.LedgerRowsAsync(_config, day, CancellationToken.None);
            // 打了上班卡、还没打下班卡的：这一天还没走完，别显示成「出勤 0 / 正常」
            bool InShift(HrProcessService.LedgerRow r) =>
                r.On1 != "—" && r.Off1 == "—" && r.Off2 == "—" && r.Absent == 0 && r.Result != "C";

            LedgerGrid.ItemsSource = rows.Select(r => new LedgerVm
            {
                EmpId = r.EmpId,
                Name = r.Name,
                Dept = r.Dept,
                On1 = r.On1,
                Off1 = InShift(r) ? "…" : r.Off1,
                On2 = r.On2,
                Off2 = r.Off2,
                TotalText = InShift(r) ? "…" : r.Total > 0 ? (r.Total / 60d).ToString("0.00") : "—",
                LateText = r.Late > 0 ? r.Late + "′" : "",
                EarlyText = r.Early > 0 ? r.Early + "′" : "",
                AbsentText = r.Absent > 0 ? r.Absent + "′" : "",
                Result = r.Result,
                ResultText = InShift(r) ? "在班" : r.Result switch
                {
                    "C" => "缺勤",
                    "A" => "迟到",
                    "B" => "早退",
                    "D" => "加班",
                    "E" => "请假",
                    "F" => "出差",
                    "G" => "调休",
                    "" => "正常",
                    _ => r.Result
                },
                ByText = r.By switch
                {
                    "dm" => "本工具补",
                    "auto" => "HR 处理",
                    "" => "未知",
                    _ => r.By
                }
            }).ToList();

            var absent = rows.Count(r => r.Result == "C");
            var dm = rows.Count(r => string.Equals(r.By, "dm", StringComparison.OrdinalIgnoreCase));
            var hours = rows.Sum(r => r.Total) / 60d;
            var onShift = rows.Count(InShift);
            PunchCountText.Text = $"{pick:MM-dd} 日账 {rows.Count:N0} 行 · 已结出勤 {hours:N1} h" +
                                  (onShift > 0 ? $" · 在班未下班 {onShift:N0} 人" : "") +
                                  $" · 缺勤 {absent:N0} 行 · 本工具补 {dm:N0} 行 / HR 处理 {rows.Count - dm:N0} 行";
            if (rows.Count == 0)
                PushStatus($"{pick:MM-dd} 日账是空的：HR 客户端「打卡记录日常处理」没跑，本工具会在 12:10 / 17:45 / 21:50 / 00:20 自动补");
            else
                PushStatus($"{pick:MM-dd} 日账已读取：{rows.Count:N0} 行");
        }
        catch (Exception ex)
        {
            PushStatus("读日账失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 采集完成后的处理：按设置的覆盖天数（含当天）重新折一遍「人 × 日」考勤，直接切到汇总页给结果。
    /// 只读 timer_original_rec / emp / emp_dept，不写 HR 任何表；入账仍由人来做。
    /// </summary>
    public async Task AutoProcessAsync(string trigger)
    {
        if (_config is null || !_config.Attendance.AutoProcess) return;

        var days = Math.Clamp(_config.Attendance.ProcessDays, 1, 31);
        var to = DateTime.Today;
        var from = to.AddDays(-(days - 1));

        _suppressRangeReload = true;
        FromPicker.SelectedDate = from;
        ToPicker.SelectedDate = to;
        _suppressRangeReload = false;

        if (!_summaryMode)
        {
            _summaryMode = true;
            ApplyTabVisual();
        }

        await LoadSummaryAsync();
        if (_summary.Count == 0) return;

        var bad = _summary.Count(r => r.Abnormal);
        var pending = _summary.Count(r => r.State == "进行中");
        var persons = _summary.Select(r => string.IsNullOrWhiteSpace(r.Card) ? r.Name : r.Card).Distinct().Count();
        var hours = _summary.Sum(r => r.Hours);

        var msg = $"{from:MM-dd}~{to:MM-dd} 处理 {_summary.Count:N0} 人日 / 出勤 {persons:N0} 人 / " +
                  $"工时 {hours:N1} h / 异常 {bad:N0} 条" + (pending > 0 ? $" / 进行中 {pending:N0}" : "");
        PushStatus($"采集后处理完成（{trigger}）：{msg}");
        _log?.Write("[考勤] 采集后处理：" + msg);

        AttendanceService.AppendRun(new AttendanceService.RunRow
        {
            At = DateTime.Now.ToString("MM-dd HH:mm:ss"),
            Kind = "处理",
            Total = 0,
            Online = 0,
            Rows = _summary.Count,
            Ok = true,
            Message = msg
        });
        LoadRuns();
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
        AttendanceService.CollectOutcome? done = null;
        try
        {
            var outcome = await AttendanceService.CollectOnceAsync(_config, "采集", CancellationToken.None);
            done = outcome;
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
                TodayHint.Text = DescribeToday(outcome.Today, outcome.Week, outcome.LastDate, outcome.LastImport);
                RunValue.Text = string.IsNullOrWhiteSpace(outcome.LastDate) ? "—" : FormatDay(outcome.LastDate);
            }
            else
            {
                WeekValue.Text = "—";
                TodayHint.Text = "读取失败：" + outcome.DbError;
            }

            RunHint.Text = outcome.Run.Message;
            LoadRuns();
            await ReloadCurrentAsync();
            await AutoProcessAsync("手动采集");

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

        // 弹窗放在跑完之后：逐台交代每台采了多少条
        if (done is not null && _config.Attendance.ShowCollectPopup)
            ShowCollectResult(done, scheduled: false);
    }

    /// <summary>采集完成后弹「逐台条数」小窗；用户点「去 HR 处理」就直接把 HR 那个窗口叫出来。</summary>
    public void ShowCollectResult(AttendanceService.CollectOutcome outcome, bool scheduled)
    {
        if (_config is null) return;
        if (scheduled && !_config.Attendance.PopupOnScheduledToo) return;

        var win = new CollectDoneWindow(outcome, scheduled);
        var owner = Window.GetWindow(this);
        if (owner is { IsLoaded: true }) win.Owner = owner;
        try
        {
            if (win.ShowDialog() == true && win.WantHrProcess) _ = ProcessAsync();
        }
        catch (Exception ex)
        {
            _log?.Write("[考勤] 弹窗异常：" + ex.Message);
        }
    }

    // ---------- 处理（对应 HR「打卡记录日常处理」，后台版） ----------

    private async void Process_Click(object sender, RoutedEventArgs e) => await ProcessAsync();

    /// <summary>
    /// 「处理」= HR 客户端里的「打卡记录日常处理」（生成日台帐），但走后台：先按班次口径试算，
    /// 弹窗给你看「谁缺、补成什么样」，确认后直接写 timer_list，**不用打开 HR 客户端**。
    /// </summary>
    public async Task ProcessAsync()
    {
        if (_config is null) return;
        if (_busy) return;

        _busy = true;
        SetBusyUi("正在按班次试算…");
        PushStatus("正在按班次试算今天的考勤…");
        try
        {
            var day = DateTime.Today.ToString("yyyyMMdd");
            // 今天要等 20:00 之后（白班下班）才判缺勤，白天弹这个窗只算已打的卡
            var plan = await HrProcessService.PreviewAsync(_config, day, includeExisting: true, CancellationToken.None,
                includeAbsent: true, finalize: HrProcessService.IsFinalized(day));
            _log?.Write("[处理] " + plan.Summary);

            var win = new HrProcessWindow(_config, plan, s => _log?.Write(s));
            var owner = Window.GetWindow(this);
            if (owner is { IsLoaded: true }) win.Owner = owner;
            win.ShowDialog();

            PushStatus(plan.Error != "" ? plan.Error : plan.Summary);
            await ReloadCurrentAsync();
        }
        catch (Exception ex)
        {
            _log?.Write("[处理] 失败：" + ex.Message);
            MessageBox.Show("试算失败：" + ex.Message, "处理", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            TodayHint.Text = DescribeToday(stats.Today, stats.Week, stats.LastDate, stats.LastImport);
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
            RailPunchSub.Text = rows.Count == 0 ? FormatDay(day) : $"{rows.Count:N0} 条 · 单日";
        }
        catch (Exception ex)
        {
            PunchCountText.Text = "读取失败：" + ex.Message;
        }
    }

    // ---------- 考勤汇总（按人按日处理） ----------

    private async Task LoadSummaryAsync()
    {
        if (_config is null) return;
        var cs = AttendanceService.ResolveConnectionString(_config);
        if (string.IsNullOrWhiteSpace(cs))
        {
            PunchCountText.Text = "未配置数据库";
            return;
        }

        var fromD = FromPicker.SelectedDate ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var toD = ToPicker.SelectedDate ?? DateTime.Today;
        if (fromD > toD) (fromD, toD) = (toD, fromD);

        PunchCountText.Text = "正在处理…";
        try
        {
            var rows = await AttendanceService.DaySummaryAsync(
                cs, fromD.ToString("yyyyMMdd"), toD.ToString("yyyyMMdd"), _config.Attendance, CancellationToken.None);
            _summary = rows;
            RenderSummary();
        }
        catch (Exception ex)
        {
            _summary = new List<AttendanceService.DaySummaryRow>();
            SummaryGrid.ItemsSource = null;
            PunchCountText.Text = "处理失败：" + ex.Message;
        }
    }

    private void RenderSummary()
    {
        var rows = _badOnly ? _summary.Where(r => r.Abnormal).ToList() : _summary;
        SummaryGrid.ItemsSource = rows
            .Select(r => new
            {
                r.EmpId,
                Name = string.IsNullOrWhiteSpace(r.Name) ? "未匹配" : r.Name,
                r.Dept,
                r.Day,
                r.InTime,
                r.OutTime,
                r.HoursText,
                r.Punches,
                r.Card,
                r.State
            })
            .ToList();

        if (_summary.Count == 0)
        {
            PunchCountText.Text = "所选区间没有打卡数据";
            RailSummarySub.Text = "暂无数据";
            return;
        }

        var persons = _summary.Select(r => string.IsNullOrWhiteSpace(r.Card) ? r.Name : r.Card).Distinct().Count();
        var totalHours = _summary.Sum(r => r.Hours);
        var bad = _summary.Count(r => r.Abnormal);
        var pending = _summary.Count(r => r.State == "进行中");
        RailSummarySub.Text = $"{_summary.Count:N0} 人日";
        PunchCountText.Text =
            $"处理 {_summary.Count:N0} 人日 · 出勤 {persons:N0} 人 · 工时合计 {totalHours:N1} h · 异常 {bad:N0} 条"
            + (pending > 0 ? $" · 进行中 {pending:N0}" : "")
            + (_badOnly ? "（只看异常）" : "");
    }

    // ---------- 导出 ----------

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_summaryMode)
        {
            ExportSummary();
            return;
        }
        ExportPunches();
    }

    private void ExportSummary()
    {
        if (_summary.Count == 0)
        {
            MessageBox.Show("当前没有汇总数据可导出。", "导出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var fromD = FromPicker.SelectedDate ?? DateTime.Today;
        var toD = ToPicker.SelectedDate ?? DateTime.Today;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出考勤汇总",
            FileName = $"考勤汇总_{fromD:yyyyMMdd}-{toD:yyyyMMdd}.csv",
            Filter = "CSV 文件 (*.csv)|*.csv"
        };
        if (dlg.ShowDialog() != true) return;

        var sb = new StringBuilder();
        var a = _config?.Attendance;
        sb.AppendLine($"# 考勤汇总 {fromD:yyyy-MM-dd} ~ {toD:yyyy-MM-dd}；班次 {a?.ShiftStart}–{a?.ShiftEnd}；宽容 {a?.GraceMinutes} 分钟");
        sb.AppendLine("工号,卡号,姓名,部门,日期,上班,下班,工时(小时),打卡次数,判定");
        foreach (var r in _summary)
        {
            sb.AppendLine(string.Join(",",
                Csv(r.EmpId), Csv(r.Card), Csv(r.Name), Csv(r.Dept), r.Day,
                r.InTime, r.OutTime, r.HoursText, r.Punches.ToString(), r.State));
        }
        try
        {
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            PushStatus($"已导出汇总 {_summary.Count} 条 → {dlg.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "导出", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportPunches()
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

    /// <summary>
    /// 「今日 N 条」这行别只说一半：今天 0 条时要讲清是采集没跑，而不是没人打卡。
    /// </summary>
    private static string DescribeToday(int today, int week, string lastDate, string lastImport)
    {
        if (today > 0) return $"今日 {today:N0} 条 · 最新 {FormatDay(lastDate)}";

        var seen = AttendanceService.PrettyStamp(lastImport);
        if (week == 0) return "今日 0 条 · 近 7 天也没有记录";
        return string.IsNullOrEmpty(seen)
            ? $"今日 0 条 · 库里最新 {FormatDay(lastDate)}（采集程序今天没跑）"
            : $"今日 0 条 · 库里最新 {FormatDay(lastDate)}（采集最后 {seen}，今天没跑）";
    }
}
