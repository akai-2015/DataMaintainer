using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly LogService _log;
    private readonly RunnerService _runner;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>考勤全局定时：每 20 秒检查一次是否到点（切到任何页面都照常跑）。</summary>
    private readonly DispatcherTimer _attTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private bool _attBusy;
    private DateTime? _lastProbeAt;
    private DateTime? _lastCollectAt;

    /// <summary>已经跑过的时间点（yyyyMMddHH:mm），防止同一个点重复采。</summary>
    private readonly HashSet<string> _doneSlots = new();
    private string _slotsDay = "";

    /// <summary>日账（timer_list）自动处理：一分钟看一眼有没有到点。</summary>
    private readonly DispatcherTimer _ledgerTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly HashSet<string> _ledgerSlots = new();
    private string _ledgerDay = "";
    private bool _ledgerBusy;
    private string _lastLedgerMsg = "";

    private TargetConfig? _current;
    private bool _loading;
    private bool _scheduleOn;
    private bool _busy;
    private DateTime? _nextRun;

    private readonly string _logDirectory;

    /// <summary>对外服务：一个端口两条路（/mcp 给智能体，/ot 给文员填加班单）。</summary>
    private readonly WebHostService _web = new();

    public MainWindow()
    {
        InitializeComponent();

        _logDirectory = Path.Combine(ConfigService.BaseDirectory, "logs");
        _log = new LogService(_logDirectory);
        _log.LineWritten += AppendLog;

        try
        {
            _config = ConfigService.Load();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message + "\n\n将使用内置示例配置启动。", "配置读取失败",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            _config = new AppConfig
            {
                Targets =
                {
                    new TargetConfig { Name = "示例目标", Type = "SqlServer" }
                }
            };
        }

        _runner = new RunnerService(_config, _log);

        if (_config.Targets.Count == 0)
            _config.Targets.Add(new TargetConfig { Name = "新目标" });

        Title = $"数据维护助手 · SQL Server / Access  v{UpdateService.VersionText}";
        NavVersion.Text = $"v{UpdateService.VersionText}";
        AttendancePane.Attach(_config, _log);
        AttendancePane.ScheduleChanged += UpdateAttendanceScheduleHint;
        LedgerPane.Attach(_config, _log);
        LedgerPane.Counted += n =>
        {
            NavLedgerBadgeText.Text = n > 0 ? n.ToString("N0") : "0";
            NavLedgerBadge.Visibility = Visibility.Visible;
            NavLedgerBadge.Background = new SolidColorBrush(n > 0
                ? Color.FromRgb(0x14, 0x3A, 0x2E)
                : Color.FromRgb(0x3F, 0x24, 0x24));
            NavLedgerBadgeText.Foreground = new SolidColorBrush(n > 0
                ? Color.FromRgb(0x74, 0xD6, 0xAE)
                : Color.FromRgb(0xF3, 0xA3, 0xA3));
        };
        ServicePane.Attach(_config, _log, _web);
        ServicePane.SettingsRequested += () => OpenSettings_Click(this, new RoutedEventArgs());
        DashboardPane.Attach(_config, _log, _web);
        DashboardPane.SettingsRequested += () => OpenSettings_Click(this, new RoutedEventArgs());
        DashboardPane.NavigateRequested += async page =>
        {
            if (!SwitchTo(page)) return;
            if (page == "attendance") await AttendancePane.ActivateAsync();
            else if (page == "service") await ServicePane.RefreshAsync();
        };
        UpdateServiceBadge();
        RefreshTargetCombo(0);
        _tick.Tick += Tick_Tick;
        _tick.Start();
        _attTimer.Tick += AttTimer_Tick;
        UpdateAttendanceScheduleHint();
        _ledgerTimer.Tick += LedgerTimer_Tick;
        if (_config.Attendance.AutoLedger) _ledgerTimer.Start();

        // 加班单到点自动通过 / 待审核提醒：写日志，主窗口也留个痕迹
        _web.Notice += msg => Dispatcher.BeginInvoke(new Action(() => _log.Write("[加班单] " + msg)));

        // 定时采集开着：先探一次活把在线数填上；采集只按时间点走，启动时不额外采
        if (_config.Attendance.AutoRefresh)
            Dispatcher.BeginInvoke(new Action(async () => await RunScheduledProbeAsync()), DispatcherPriority.ApplicationIdle);
        _web.CollectAsync = McpCollectAsync;

        // 设备直采守护进程（zk_daemon.js）如果没在跑，就把它拉起来——不然库里的打卡会一整天不动
        if (AttendanceService.EnsureSyncDaemon(_config, out var daemonMsg))
            _log.Write("[考勤] " + daemonMsg);

        Closing += (_, _) =>
        {
            _tick.Stop();
            _attTimer.Stop();
            _ledgerTimer.Stop();
            _ = _web.StopAsync();
        };

        // 对外服务（MCP + 加班单网页）：设置里开着就自启
        if (_config.Web.Enabled)
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await _web.StartAsync(_config, _log, _config.Web.Port);
                UpdateServiceBadge();
                await ServicePane.RefreshAsync();
            }), DispatcherPriority.ApplicationIdle);

        // 仪表盘先出数（探活 + 台账试算都在后台跑，不挡窗口）
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            await Task.Delay(400);
            await DashboardPane.ActivateAsync();
        }), DispatcherPriority.Background);

        _log.Write($"程序启动，配置文件：{ConfigService.ConfigPath}");
        foreach (var target in _config.Targets)
            _log.Write($"已加载目标：{target.Name}（{target.Type}，{target.Tasks.Count} 个动作）");

        if (_config.AutoStartSchedule)
            Dispatcher.BeginInvoke(new Action(StartTimer), DispatcherPriority.Background);

        // 启动后自动检查更新（设置里可关），失败只写日志
        if (_config.Update.CheckOnStartup)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(1200);
                await CheckUpdateAsync(true);
            }), DispatcherPriority.ApplicationIdle);
        }
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action<string>(AppendLog), line);
            return;
        }

        LogBox.AppendText(line + Environment.NewLine);
        if (LogBox.LineCount > 4000)
            LogBox.Text = string.Join(Environment.NewLine, LogBox.Text.Split('\n').TakeLast(2000));
        LogBox.ScrollToEnd();
    }

    // ---------- 目标 ----------

    private void RefreshTargetCombo(int index)
    {
        _loading = true;
        TargetCombo.ItemsSource = _config.Targets.Select(t => t.Name).ToList();

        if (_config.Targets.Count == 0)
        {
            _current = null;
            _loading = false;
            ActionHint.Text = "";
            return;
        }

        var i = Math.Clamp(index, 0, _config.Targets.Count - 1);
        TargetCombo.SelectedIndex = i;
        _current = _config.Targets[i];
        _loading = false;

        LoadCurrent();
    }

    private void LoadCurrent()
    {
        UpdateActionHint();
        var attendance = _config.Attendance;
        NavTargetText.Text = attendance.Devices.Count > 0
            ? $"目标：{_current?.Name ?? "—"} · 设备 {attendance.Devices.Count} 台"
            : $"目标：{_current?.Name ?? "—"}";
        NavTargetText.ToolTip = NavTargetText.Text;

        InfoType.Text = _current is null ? "—" : (_current.IsAccess ? "Access 文件" : "SQL Server");
        InfoTasks.Text = _current is null ? "—" : $"{_current.Tasks.Count} 个";
        InfoKeep.Text = $"{_config.KeepBackups} 份";
    }

    /// <summary>按钮下面那两行说明，随目标自动换。</summary>
    private void UpdateActionHint()
    {
        var target = _current;
        if (target is null)
        {
            ActionHint.Text = "";
            return;
        }

        var del = RunnerService.Pick(target, "Delete");
        var rep = RunnerService.Pick(target, "Replace");
        var sb = new StringBuilder();

        if (del.Count > 0)
        {
            var tables = string.Join(" / ", del.Select(t => t.Name.Replace("清空 ", "")));
            sb.AppendLine($"删除：清空 {tables} 共 {del.Count} 张表"
                          + (target.IsAccess ? "。" : "，并把自增重置为 1。"));
        }

        if (rep.Count > 0)
        {
            var code = EffectiveAuthCode(target);
            var tip = string.IsNullOrWhiteSpace(code)
                ? "还没填，请到「设置…」里填"
                : $"已填好（{Mask(code)}）";
            sb.AppendLine($"替换：把本库 app_para 里 para_id = soft_ver_auth 的值改成这个库的授权码，目前{tip}。");
        }

        sb.Append($"每次执行前都会自动备份，只保留最近 {_config.KeepBackups} 份；备份失败会直接中止，不会动数据。");
        ActionHint.Text = sb.ToString().TrimEnd();

        DeleteButton.IsEnabled = del.Count > 0;
        ReplaceButton.IsEnabled = rep.Count > 0;
    }

    /// <summary>这个库实际会用哪个授权码：目标自己填了就用它，否则用默认值。</summary>
    private string EffectiveAuthCode(TargetConfig target) =>
        string.IsNullOrWhiteSpace(target.AuthCode) ? _config.AuthCode : target.AuthCode;

    /// <summary>授权码只露头尾，避免整串贴在界面上。</summary>
    private static string Mask(string code)
    {
        code = code.Trim();
        if (code.Length <= 8) return code;
        return code[..4] + "…" + code[^4..];
    }

    private void TargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var i = TargetCombo.SelectedIndex;
        if (i < 0 || i >= _config.Targets.Count) return;

        _current = _config.Targets[i];
        UpdateActionHint();
        SetStatus($"已切换到目标：{_current.Name}");
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_config) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        _log.Write("设置已保存。" + Environment.NewLine + $"  → {ConfigService.ConfigPath}");
        RefreshTargetCombo(0);
        AttendancePane.Attach(_config, _log);
        ServicePane.Attach(_config, _log, _web);
        LedgerPane.Attach(_config, _log);
        _lastProbeAt = null;
        _lastCollectAt = null;
        UpdateAttendanceScheduleHint();
        RestartWebIfNeeded();
        SetStatus("设置已保存");
        SetBusy(_busy, null);
    }

    /// <summary>设置改完：端口/开关变了就把服务按新参数重起一遍。</summary>
    private void RestartWebIfNeeded()
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            await _web.StopAsync();
            if (_config.Web.Enabled) await _web.StartAsync(_config, _log, _config.Web.Port);
            UpdateServiceBadge();
            await ServicePane.RefreshAsync();
        }), DispatcherPriority.Background);
    }

    private void UpdateServiceBadge()
    {
        var on = _web.Running;
        NavServiceBadge.Visibility = Visibility.Visible;
        NavServiceBadge.Background = new SolidColorBrush(on
            ? Color.FromRgb(0x14, 0x3A, 0x2E)
            : Color.FromRgb(0x1E, 0x2A, 0x3C));
        NavServiceBadgeText.Foreground = new SolidColorBrush(on
            ? Color.FromRgb(0x74, 0xD6, 0xAE)
            : Color.FromRgb(0x7C, 0x8F, 0xA8));
        NavServiceBadgeText.Text = on ? "开" : "关";
    }

    /// <summary>MCP 那边调 attendance_collect 时走这里：跟手动采集同一套逻辑。</summary>
    private async Task<string> McpCollectAsync()
    {
        var outcome = await AttendanceService.CollectOnceAsync(_config, "采集(MCP)", CancellationToken.None);
        var online = outcome.Probes.Count(x => x.Online);
        UpdateAttendanceBadge(online, outcome.Probes.Count);
        AttendancePane.OnExternalRun("采集", outcome.Run.Message);
        _log.Write("[服务] MCP 触发采集：" + outcome.Run.Message);

        var lines = outcome.Devices.Select(d =>
            d.Online
                ? $"  · {d.Name}：今日 {d.Today:N0} 条（本次新增 {d.Delta:N0}），最近 {d.LastText}"
                : $"  · {d.Name}：离线（{d.Error}）");
        return $"采集完成：{online}/{outcome.Probes.Count} 台在线，今日打卡正本 {outcome.Today:N0} 条，" +
               $"近 7 天 {outcome.Week:N0} 条。\n" + string.Join("\n", lines);
    }

    // ---------- 执行 ----------

    private async void BackupOnly_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var target = _current;
        SetBusy(true, "正在备份…");
        try
        {
            await Task.Run(() => _runner.BackupOnlyAsync(target, CancellationToken.None));
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var target = _current;

        var tasks = RunnerService.Pick(target, "Delete");
        if (tasks.Count == 0)
        {
            MessageBox.Show("当前目标没有可清空的表。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var tables = string.Join("\n", tasks.Select(t => "  · " + t.Name.Replace("清空 ", "")));
        var confirm = MessageBox.Show(
            $"将清空 {target.Name} 里的 {tasks.Count} 张表：\n\n{tables}\n\n" +
            $"执行前会自动备份，只保留最近 {_config.KeepBackups} 份。继续？",
            "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        SetBusy(true, $"正在删除 {target.Name} 的数据…");
        try
        {
            var ok = await Task.Run(() => _runner.RunAsync(target, tasks, CancellationToken.None));
            SetStatus(ok ? "删除完成" : "删除失败，详见日志");
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private async void Replace_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var target = _current;

        var tasks = RunnerService.Pick(target, "Replace");
        if (tasks.Count == 0)
        {
            MessageBox.Show("当前目标没有可替换的内容。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var code = EffectiveAuthCode(target).Trim();
        if (string.IsNullOrWhiteSpace(code))
        {
            MessageBox.Show($"“{target.Name}”还没有填授权码。\n\n请点「设置…」，在「数据库连接 → 授权码」里填这个库自己的码（或填下面的默认授权码）后再点替换。",
                "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(
            $"将把 {target.Name} 里 app_para 的 soft_ver_auth 替换成：\n\n  {code}\n\n" +
            $"执行前会自动备份，只保留最近 {_config.KeepBackups} 份。继续？",
            "确认替换", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        SetBusy(true, $"正在替换 {target.Name} 的参数…");
        try
        {
            var ok = await Task.Run(() => _runner.RunAsync(target, tasks, CancellationToken.None));
            SetStatus(ok ? "替换完成" : "替换失败，详见日志");
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    // ---------- 定时 ----------

    private void StartTimer_Click(object sender, RoutedEventArgs e) => StartTimer();

    private void StartTimer()
    {
        if (_config.IntervalMinutes <= 0) _config.IntervalMinutes = 60;

        _scheduleOn = true;
        _nextRun = DateTime.Now.AddMinutes(_config.IntervalMinutes);
        StartTimerButton.IsEnabled = false;
        StopTimerButton.IsEnabled = true;
        _log.Write($"定时已启动：每 {_config.IntervalMinutes} 分钟执行一次（删除 + 替换，先备份），首次 {_nextRun:HH:mm:ss}。");
        UpdateScheduleText();
    }

    private void StopTimer_Click(object sender, RoutedEventArgs e)
    {
        _scheduleOn = false;
        _nextRun = null;
        StartTimerButton.IsEnabled = true;
        StopTimerButton.IsEnabled = false;
        ScheduleText.Text = "定时未启动";
        _log.Write("定时已停止。");
    }

    private async void Tick_Tick(object? sender, EventArgs e)
    {
        if (!_scheduleOn || _nextRun is null) return;

        var left = _nextRun.Value - DateTime.Now;
        if (left > TimeSpan.Zero)
        {
            UpdateScheduleText();
            return;
        }

        _nextRun = DateTime.Now.AddMinutes(_config.IntervalMinutes);
        UpdateScheduleText();

        if (_busy || _runner.IsRunning) return;

        SetBusy(true, "定时任务执行中…");
        _log.Write("定时到点，开始执行各目标（删除 + 替换，先备份）。");
        try
        {
            await Task.Run(() => _runner.RunAllAsync(CancellationToken.None));
            SetStatus("定时执行完成");
        }
        catch (Exception ex)
        {
            _log.Write("定时执行异常：" + ex.Message);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void UpdateScheduleText()
    {
        if (!_scheduleOn || _nextRun is null)
        {
            ScheduleText.Text = "定时未启动";
            return;
        }

        var left = _nextRun.Value - DateTime.Now;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        ScheduleText.Text = $"定时：每 {_config.IntervalMinutes} 分钟 · 下次 {_nextRun:MM-dd HH:mm:ss}（剩 {(int)left.TotalMinutes:00}:{left.Seconds:00}）";
    }

    // ---------- 升级 ----------

    private bool _checkingUpdate;

    private async void Upgrade_Click(object sender, RoutedEventArgs e) => await CheckUpdateAsync(false);

    /// <summary>silent = 启动时自动检查，失败只在日志里记一笔，不打扰。</summary>
    private async Task CheckUpdateAsync(bool silent)
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;

        try
        {
            if (!silent)
            {
                SetStatus("正在检查升级…");
                _log.Write($"正在检查升级（当前 v{UpdateService.VersionText}）…");
            }

            UpdateInfo? info;
            try
            {
                info = await Task.Run(() => UpdateService.CheckAsync(_config.Update, CancellationToken.None));
            }
            catch (Exception ex)
            {
                _log.Write("升级检查失败：" + ex.Message);
                if (silent) return;
                MessageBox.Show(ex.Message, "升级", MessageBoxButton.OK, MessageBoxImage.Warning);
                SetStatus("升级检查失败");
                return;
            }

            var latest = UpdateService.ParseVersion(info?.Version);
            var current = UpdateService.CurrentVersion;

            if (info is null || latest is null || latest <= current)
            {
                _log.Write($"已是最新版本（v{UpdateService.VersionText}）。");
                SetStatus("已是最新版本");
                if (!silent)
                    MessageBox.Show($"已是最新版本：v{UpdateService.VersionText}。", "升级",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _log.Write($"发现新版本 {info.Version}（当前 v{UpdateService.VersionText}）。");
            SetStatus($"发现新版本 {info.Version}");

            var notes = string.IsNullOrWhiteSpace(info.Notes) ? "" : $"\n\n更新说明：\n{Trim(info.Notes, 600)}\n";
            var ask = MessageBox.Show(
                $"发现新版本 {info.Version}（当前 v{UpdateService.VersionText}）。{notes}\n现在下载并升级吗？\n\n" +
                "升级会先下载整包，然后自动关闭程序、替换文件并重新启动。",
                "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ask != MessageBoxResult.Yes)
            {
                _log.Write("用户取消升级。");
                return;
            }

            var zip = Path.Combine(Path.GetTempPath(), "DataMaintainerUpdate",
                $"DataMaintainer-{latest}.zip");
            var progress = new Progress<double>(p => SetStatus($"正在下载 {info.Version} · {p:0}%"));

            SetBusy(true, $"正在下载 {info.Version}…");
            try
            {
                await Task.Run(() => UpdateService.DownloadAsync(info, zip, progress, CancellationToken.None));
            }
            catch (Exception ex)
            {
                _log.Write("下载升级包失败：" + ex.Message);
                MessageBox.Show("下载失败：" + ex.Message, "升级失败", MessageBoxButton.OK, MessageBoxImage.Error);
                SetStatus("下载失败");
                return;
            }
            finally
            {
                SetBusy(false, null);
            }

            var apply = MessageBox.Show(
                $"升级包已下载：\n{zip}\n\n现在替换并重启程序？（建议先确认没有正在执行的任务）",
                "开始升级", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (apply != MessageBoxResult.Yes)
            {
                _log.Write("升级包已下载，用户选择稍后手动升级。");
                SetStatus("升级包已下载，未替换");
                return;
            }

            UpdateService.ApplyAndRestart(zip, _log);
        }
        finally
        {
            _checkingUpdate = false;
        }
    }

    private static string Trim(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    // ---------- 左侧菜单 ----------

    private string _page = "dashboard";

    private async void NavDash_Click(object sender, RoutedEventArgs e)
    {
        if (!SwitchTo("dashboard")) return;
        await DashboardPane.ActivateAsync();
    }

    private void NavMaintain_Click(object sender, RoutedEventArgs e) => SwitchTo("maintain");

    private async void NavAttendance_Click(object sender, RoutedEventArgs e)
    {
        if (!SwitchTo("attendance")) return;
        await AttendancePane.ActivateAsync();
    }

    private async void NavService_Click(object sender, RoutedEventArgs e)
    {
        if (!SwitchTo("service")) return;
        await ServicePane.RefreshAsync();
    }

    private async void NavLedger_Click(object sender, RoutedEventArgs e)
    {
        if (!SwitchTo("ledger")) return;
        await LedgerPane.ActivateAsync();
    }

    /// <summary>五页互斥切换；返回 true 表示真的换了页（需要拉数据的才去拉）。</summary>
    private bool SwitchTo(string page)
    {
        if (_page == page) return false;
        _page = page;

        DashboardPane.Visibility = page == "dashboard" ? Visibility.Visible : Visibility.Collapsed;
        MaintenancePane.Visibility = page == "maintain" ? Visibility.Visible : Visibility.Collapsed;
        AttendancePane.Visibility = page == "attendance" ? Visibility.Visible : Visibility.Collapsed;
        LedgerPane.Visibility = page == "ledger" ? Visibility.Visible : Visibility.Collapsed;
        ServicePane.Visibility = page == "service" ? Visibility.Visible : Visibility.Collapsed;

        NavDash.Style = (Style)FindResource(page == "dashboard" ? "NavItemActive" : "NavItem");
        NavMaintain.Style = (Style)FindResource(page == "maintain" ? "NavItemActive" : "NavItem");
        NavAttendance.Style = (Style)FindResource(page == "attendance" ? "NavItemActive" : "NavItem");
        NavLedger.Style = (Style)FindResource(page == "ledger" ? "NavItemActive" : "NavItem");
        NavService.Style = (Style)FindResource(page == "service" ? "NavItemActive" : "NavItem");

        var target = page == "dashboard" ? (UIElement)DashboardPane
            : page == "attendance" ? AttendancePane
            : page == "ledger" ? LedgerPane
            : page == "service" ? ServicePane
            : MaintenancePane;
        FadeIn(target);
        return true;
    }

    /// <summary>切页时 160ms 淡入，不打断操作。</summary>
    private static void FadeIn(UIElement element)
    {
        element.Opacity = 0;
        element.BeginAnimation(UIElement.OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            });
    }

    // ---------- 考勤定时（全局，与当前页面无关） ----------

    private void UpdateAttendanceScheduleHint()
    {
        var a = _config.Attendance;
        if (a.AutoRefresh)
        {
            var times = CollectSchedule.Normalize(a.CollectTimes);
            _attTimer.Start();
            NavScheduleDot.Fill = new SolidColorBrush(Color.FromRgb(0x3F, 0x8C, 0xFF));
            var next = CollectSchedule.Next(DateTime.Now, times);
            NavScheduleText.Text = $"定时采集 · 每日 {times.Count} 次 · 下次 {next:HH:mm}";
            NavScheduleText.ToolTip = $"采集时间点：{CollectSchedule.Describe(times)}\n检测间隔 {a.ProbeMinutes} 分钟（只探活，不采集）";
        }
        else
        {
            _attTimer.Stop();
            NavScheduleDot.Fill = new SolidColorBrush(Color.FromRgb(0x39, 0x4B, 0x63));
            NavScheduleText.Text = "定时任务未启用";
            NavScheduleText.ToolTip = null;
        }
    }

    private async void AttTimer_Tick(object? sender, EventArgs e)
    {
        if (_attBusy) return;
        var a = _config.Attendance;
        if (!a.AutoRefresh) return;

        var now = DateTime.Now;
        var times = CollectSchedule.Normalize(a.CollectTimes);
        if (times.Count == 0) return;

        // 跨天就把「今天跑过哪些点」清空
        var dayKey = now.ToString("yyyyMMdd");
        if (_slotsDay != dayKey)
        {
            _doneSlots.Clear();
            _slotsDay = dayKey;
        }

        // 到点就采（错过 30 分钟内还会补一次，程序刚开起来也能补上）
        var due = CollectSchedule.Due(now, times, _doneSlots);
        if (due is { } slot)
        {
            _doneSlots.Add(CollectSchedule.Key(slot.At, slot.Label));
            // 准点（前后 5 分钟内）才弹「采集完成」；补采不弹，免得重启几次就被弹几次
            var late = (now - slot.At).TotalMinutes;
            await RunScheduledCollectAsync(slot.Label, popup: late <= 5);
            return;
        }

        // 探活按分钟间隔走，只为了导航上的在线数，不读库
        var probeDue = _lastProbeAt is null || (now - _lastProbeAt.Value).TotalMinutes >= Math.Max(1, a.ProbeMinutes);
        if (probeDue) await RunScheduledProbeAsync();
    }

    // ---------- 日账（timer_list）自动处理 ----------

    private async void LedgerTimer_Tick(object? sender, EventArgs e)
    {
        if (_ledgerBusy) return;
        var a = _config.Attendance;
        if (!a.AutoLedger) return;

        var now = DateTime.Now;
        var dayKey = now.ToString("yyyyMMdd");
        if (_ledgerDay != dayKey)
        {
            _ledgerSlots.Clear();
            _ledgerDay = dayKey;
        }

        foreach (var raw in a.LedgerTimes ?? new List<string>())
        {
            if (!TryParseHm(raw, out var t)) continue;
            var late = (now - now.Date.Add(t)).TotalMinutes;
            if (late < 0 || late > 30) continue;
            var key = dayKey + "|" + t.ToString(@"hh\:mm");
            if (!_ledgerSlots.Add(key)) continue;
            await RunLedgerAsync(t);
            return;
        }
    }

    private async Task RunLedgerAsync(TimeSpan at)
    {
        _ledgerBusy = true;
        try
        {
            var a = _config.Attendance;
            var parts = new List<string>();

            // 当天没下班之前只算已打的卡；20:00 之后（班次都结束了）才结账判缺勤、补缺勤行
            var today = DateTime.Today.ToString("yyyyMMdd");
            var finalToday = DateTime.Now.Hour >= 20;
            var r1 = await AutoLedgerService.RunAsync(_config, today, a.LedgerAbsentRows, CancellationToken.None,
                finalize: finalToday);
            parts.Add("今天 " + r1.Summary);

            // 零点那一跑，把昨天再收一遍（最后一张卡/加班跨零点都在里面），昨天一定是结账
            if (at.Hours < 6)
            {
                var y = DateTime.Today.AddDays(-1).ToString("yyyyMMdd");
                var r2 = await AutoLedgerService.RunAsync(_config, y, a.LedgerAbsentRows, CancellationToken.None);
                parts.Add("昨天 " + r2.Summary);
            }

            _lastLedgerMsg = string.Join("；", parts);
            _log.Write($"[日账] 自动处理 {at:hh\\:mm}：{_lastLedgerMsg}");
            AttendancePane.OnExternalRun("日账", _lastLedgerMsg);
            if (_page == "ledger") await LedgerPane.ReloadAsync();
        }
        catch (Exception ex)
        {
            _log.Write("[日账] 自动处理失败：" + ex.Message);
        }
        finally
        {
            _ledgerBusy = false;
        }
    }

    private static bool TryParseHm(string s, out TimeSpan t)
    {
        t = TimeSpan.Zero;
        var p = (s ?? "").Trim().Split(':');
        if (p.Length != 2) return false;
        if (!int.TryParse(p[0], out var hh) || !int.TryParse(p[1], out var mm)) return false;
        if (hh is < 0 or > 23 || mm is < 0 or > 59) return false;
        t = new TimeSpan(hh, mm, 0);
        return true;
    }

    private async Task RunScheduledProbeAsync()
    {
        _attBusy = true;
        try
        {
            var outcome = await AttendanceService.ProbeOnceAsync(_config, true, CancellationToken.None);
            _lastProbeAt = DateTime.Now;
            var online = outcome.Probes.Count(x => x.Online);
            UpdateAttendanceBadge(online, outcome.Probes.Count);
            AttendancePane.OnExternalRun("检测", outcome.Run.Message);
            _log.Write("[考勤] 定时检测：" + outcome.Run.Message);
        }
        catch (Exception ex)
        {
            _log.Write("[考勤] 定时检测失败：" + ex.Message);
        }
        finally
        {
            _attBusy = false;
            UpdateAttendanceScheduleHint();
        }
    }

    private async Task RunScheduledCollectAsync(string? slot = null, bool popup = true)
    {
        _attBusy = true;
        try
        {
            var outcome = await AttendanceService.CollectOnceAsync(_config, slot is null ? "采集(定时)" : $"采集(定时 {slot})",
                CancellationToken.None);
            _lastCollectAt = DateTime.Now;
            _lastProbeAt = DateTime.Now;

            var online = outcome.Probes.Count(x => x.Online);
            UpdateAttendanceBadge(online, outcome.Probes.Count);
            AttendancePane.OnExternalRun("采集", outcome.Run.Message);
            _log.Write($"[考勤] 定时采集{(slot is null ? "" : $" {slot}")}：" + outcome.Run.Message);

            // 准点采集才弹逐台条数（补采不弹，可在「设置 → 考勤与采集」整个关掉）
            if (popup && _config.Attendance.ShowCollectPopup && _config.Attendance.PopupOnScheduledToo)
                AttendancePane.ShowCollectResult(outcome, scheduled: true);
            else
                UpdateAttendanceScheduleHint();
        }
        catch (Exception ex)
        {
            _log.Write("[考勤] 定时采集失败：" + ex.Message);
        }
        finally
        {
            _attBusy = false;
            UpdateAttendanceScheduleHint();
        }
    }

    private void UpdateAttendanceBadge(int online, int total)
    {
        if (total <= 0)
        {
            NavAttendanceBadge.Visibility = Visibility.Collapsed;
            return;
        }
        NavAttendanceBadge.Visibility = Visibility.Visible;
        NavAttendanceBadgeText.Text = $"{online}/{total}";
        NavAttendanceBadge.Background = new SolidColorBrush(online == total
            ? Color.FromRgb(0x14, 0x3A, 0x2E)
            : Color.FromRgb(0x3F, 0x24, 0x24));
        NavAttendanceBadgeText.Foreground = new SolidColorBrush(online == total
            ? Color.FromRgb(0x74, 0xD6, 0xAE)
            : Color.FromRgb(0xF3, 0xA3, 0xA3));
    }

    // ---------- 杂项 ----------

    private void SetStatus(string text) => StatusText.Text = text;

    private void SetBusy(bool busy, string? status)
    {
        _busy = busy;
        if (status is not null) SetStatus(status);

        StartTimerButton.IsEnabled = !busy && !_scheduleOn;
        StopTimerButton.IsEnabled = !busy && _scheduleOn;

        var hasDelete = _current is not null && RunnerService.Pick(_current, "Delete").Count > 0;
        var hasReplace = _current is not null && RunnerService.Pick(_current, "Replace").Count > 0;
        DeleteButton.IsEnabled = !busy && hasDelete;
        ReplaceButton.IsEnabled = !busy && hasReplace;
        UpgradeButton.IsEnabled = !busy && !_checkingUpdate;
    }
}

