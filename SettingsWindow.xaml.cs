using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DataMaintainer.Models;
using DataMaintainer.Services;
using Microsoft.Win32;

namespace DataMaintainer;

/// <summary>设置窗口：连接信息、备份与定时、以及各动作背后的语句。</summary>
public partial class SettingsWindow : Window
{
    private readonly AppConfig _original;   // 主窗口持有的对象，保存时回填
    private readonly AppConfig _config;     // 本次编辑用的副本
    private readonly ObservableCollection<TaskRow> _rows = new();

    private TargetConfig? _current;
    private bool _loading;
    private bool _syncingSql;

    public SettingsWindow(AppConfig config)
    {
        InitializeComponent();

        NavTarget.IsChecked = true;

        _original = config;
        _config = ConfigService.Clone(config);
        TaskList.ItemsSource = _rows;

        KeepBox.Text = _config.KeepBackups.ToString();
        IntervalBox.Text = _config.IntervalMinutes.ToString();
        TimeoutBox.Text = _config.CommandTimeoutSeconds.ToString();
        AutoStartCheck.IsChecked = _config.AutoStartSchedule;

        AuthCodeBox.Text = _config.AuthCode;
        AutoUpdateCheck.IsChecked = _config.Update.CheckOnStartup;
        VersionText.Text = $"当前版本 v{UpdateService.VersionText}";

        LoadAttendance();
        LoadWeb();

        if (_config.Targets.Count == 0)
            _config.Targets.Add(new TargetConfig { Name = "新目标" });

        RefreshTargetCombo(0);
    }

    // ---------- 分类切换 ----------

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PaneTarget is null) return;
        if (sender is RadioButton rb && rb.Tag is string pane) ShowPane(pane);
    }

    private void ShowPane(string pane)
    {
        PaneTarget.Visibility = pane == "target" ? Visibility.Visible : Visibility.Collapsed;
        PaneBackup.Visibility = pane == "backup" ? Visibility.Visible : Visibility.Collapsed;
        PaneAuth.Visibility = pane == "auth" ? Visibility.Visible : Visibility.Collapsed;
        PaneAttendance.Visibility = pane == "attendance" ? Visibility.Visible : Visibility.Collapsed;
        PaneWeb.Visibility = pane == "web" ? Visibility.Visible : Visibility.Collapsed;
        PaneSql.Visibility = pane == "sql" ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- 目标 ----------

    private void RefreshTargetCombo(int index)
    {
        _loading = true;
        TargetCombo.ItemsSource = _config.Targets.Select(t => t.Name).ToList();
        var i = Math.Clamp(index, 0, Math.Max(0, _config.Targets.Count - 1));
        TargetCombo.SelectedIndex = i;
        _current = _config.Targets.Count > 0 ? _config.Targets[i] : null;
        _loading = false;
        if (_current is not null) LoadTarget(_current);
    }

    private void LoadTarget(TargetConfig target)
    {
        _loading = true;
        NameBox.Text = target.Name;
        TypeCombo.SelectedIndex = target.IsAccess ? 1 : 0;
        ConnectionBox.Text = target.ConnectionString;
        MdbPathBox.Text = target.MdbPath;
        MdbPwdBox.Password = target.MdbPassword;
        BackupDirBox.Text = target.BackupDirectory;
        TargetAuthBox.Text = target.AuthCode;
        SkipBackupCheck.IsChecked = target.SkipBackup;
        ConnectionBox.IsEnabled = !target.IsAccess;
        MdbPathBox.IsEnabled = target.IsAccess;
        MdbPwdBox.IsEnabled = target.IsAccess;
        _loading = false;

        _rows.Clear();
        foreach (var task in target.Tasks)
            _rows.Add(new TaskRow(task));

        TaskList.SelectedIndex = _rows.Count > 0 ? 0 : -1;
        if (_rows.Count == 0) ShowSql("");
    }

    private void TargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var i = TargetCombo.SelectedIndex;
        if (i < 0 || i >= _config.Targets.Count) return;
        _current = _config.Targets[i];
        LoadTarget(_current);
    }

    private void TypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var isAccess = TypeCombo.SelectedIndex == 1;
        ConnectionBox.IsEnabled = !isAccess;
        MdbPathBox.IsEnabled = isAccess;
        MdbPwdBox.IsEnabled = isAccess;
    }

    private void AddTarget_Click(object sender, RoutedEventArgs e)
    {
        var target = new TargetConfig { Name = $"新目标 {_config.Targets.Count + 1}" };
        _config.Targets.Add(target);
        RefreshTargetCombo(_config.Targets.Count - 1);
    }

    private void RemoveTarget_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (_config.Targets.Count <= 1)
        {
            MessageBox.Show("至少保留一个目标。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show($"确定删除目标“{_current.Name}”？只删配置，不动数据库和已有备份。", "确认删除",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _config.Targets.Remove(_current);
        RefreshTargetCombo(0);
    }

    private void BrowseMdb_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 Access 数据库",
            Filter = "Access 数据库|*.mdb;*.accdb|所有文件|*.*"
        };
        if (dialog.ShowDialog() == true)
            MdbPathBox.Text = dialog.FileName;
    }

    private void BrowseBackupDir_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择备份目录" };
        if (dialog.ShowDialog() == true)
            BackupDirBox.Text = dialog.FolderName;
    }

    /// <summary>打开当前目标的备份目录（就是主界面原来那颗按钮，挪进设置里了）。</summary>
    private void OpenBackupDir_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            MessageBox.Show("先在「数据库连接」里选一个目标。", "备份目录",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            FlushIntoTarget(_current);
            var dir = BackupService.ResolveDirectory(_config, _current);
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"")
            {
                UseShellExecute = true
            });
            DirHint.Text = $"备份目录：{dir}";
        }
        catch (Exception ex)
        {
            MessageBox.Show("打不开备份目录：" + ex.Message, "备份目录", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>打开运行日志目录。</summary>
    private void OpenLogDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = System.IO.Path.Combine(ConfigService.BaseDirectory, "logs");
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"")
            {
                UseShellExecute = true
            });
            DirHint.Text = $"日志目录：{dir}";
        }
        catch (Exception ex)
        {
            MessageBox.Show("打不开日志目录：" + ex.Message, "运行日志", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        FlushIntoTarget(_current);

        try
        {
            var info = await Task.Run(() => DatabaseService.TestAsync(_current, _config.CommandTimeoutSeconds, CancellationToken.None));
            MessageBox.Show(info, "连接成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "连接失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------- 语句 ----------

    private void ShowSql(string sql)
    {
        _syncingSql = true;
        SqlBox.Text = sql;
        SqlBox.IsEnabled = _rows.Count > 0;
        _syncingSql = false;
    }

    private void TaskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowSql((TaskList.SelectedItem as TaskRow)?.Task.Sql ?? "");
    }

    private void SqlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingSql) return;
        if (TaskList.SelectedItem is TaskRow row)
            row.Task.Sql = SqlBox.Text;
    }

    // ---------- 保存 ----------

    private void FlushIntoTarget(TargetConfig target)
    {
        target.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? target.Name : NameBox.Text.Trim();
        target.Type = TypeCombo.SelectedIndex == 1 ? "Access" : "SqlServer";
        target.ConnectionString = ConnectionBox.Text.Trim();
        target.MdbPath = MdbPathBox.Text.Trim();
        target.MdbPassword = MdbPwdBox.Password;
        target.BackupDirectory = BackupDirBox.Text.Trim();
        target.AuthCode = TargetAuthBox.Text.Trim();
        target.SkipBackup = SkipBackupCheck.IsChecked == true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not null) FlushIntoTarget(_current);

        // 定时采集开着就必须满足时间点规则：≥4 个、相邻 ≥60 分钟，不合规不让存
        if (AutoRefreshCheck.IsChecked == true && !ValidateTimes(out var timeMessage))
        {
            NavAttendance.IsChecked = true;
            ShowPane("attendance");
            MessageBox.Show("定时采集的时间点还不合规：\n\n" + timeMessage +
                            "\n\n至少 4 个时间点、相邻两个至少隔 1 小时；加班一天有 6 次打卡，点太少会漏看。",
                "时间点还没配好", MessageBoxButton.OK, MessageBoxImage.Warning);
            AddTimeButton.Focus();
            return;
        }

        if (int.TryParse(KeepBox.Text.Trim(), out var keep) && keep > 0) _config.KeepBackups = keep;
        if (int.TryParse(IntervalBox.Text.Trim(), out var interval) && interval > 0) _config.IntervalMinutes = interval;
        if (int.TryParse(TimeoutBox.Text.Trim(), out var timeout) && timeout > 0) _config.CommandTimeoutSeconds = timeout;
        _config.AutoStartSchedule = AutoStartCheck.IsChecked == true;

        _config.AuthCode = AuthCodeBox.Text.Trim();
        _config.Update.Repository = UpdateSettings.DefaultRepository;
        _config.Update.CheckOnStartup = AutoUpdateCheck.IsChecked == true;

        SaveAttendance();
        SaveWeb();

        var noBackupDir = _config.Targets
            .Where(t => !t.IsAccess && !t.SkipBackup && string.IsNullOrWhiteSpace(t.BackupDirectory))
            .Select(t => "  · " + t.Name)
            .ToList();

        if (noBackupDir.Count > 0)
        {
            MessageBox.Show(
                "这些 SQL Server 目标没填「备份到」：\n\n" + string.Join("\n", noBackupDir) +
                "\n\n程序会自动改用 SQL Server 自己的默认备份目录；读不到就备份失败、本次修改中止。" +
                "本机路径服务器是写不了的，建议直接填服务器端路径，例如 D:\\DataMaintainerBackup\\库名。",
                "备份目录提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        try
        {
            ConfigService.CopyInto(_config, _original);
            ConfigService.Save(_original);
        }
        catch (Exception ex)
        {
            MessageBox.Show("保存失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    // ---------- 考勤与采集 ----------

    private void LoadAttendance()
    {
        var att = _config.Attendance;
        AutoRefreshCheck.IsChecked = att.AutoRefresh;
        ProbeMinutesBox.Text = att.ProbeMinutes.ToString();
        ProbeTimeoutBox.Text = att.ProbeTimeoutMs.ToString();
        AttConnBox.Text = att.ConnectionString;
        ShiftStartBox.Text = att.ShiftStart;
        ShiftEndBox.Text = att.ShiftEnd;
        GraceBox.Text = att.GraceMinutes.ToString();
        AutoProcessCheck.IsChecked = att.AutoProcess;
        ProcessDaysBox.Text = att.ProcessDays.ToString();

        _collectTimes = CollectSchedule.Normalize(att.CollectTimes);
        if (_collectTimes.Count == 0) _collectTimes = CollectSchedule.Normalize(CollectSchedule.Default);
        RenderTimes();

        DeviceBox.Text = string.Join(Environment.NewLine, att.Devices.Select(d =>
            string.Join(",", d.Ip, d.Name, d.SourceId, d.Location)));

        SyncScriptBox.Text = att.SyncScript;
        SyncNodeBox.Text = att.SyncNode;
        SyncTimeoutBox.Text = att.SyncTimeoutSeconds.ToString();
    }

    private void SaveAttendance()
    {
        var att = _config.Attendance;
        att.AutoRefresh = AutoRefreshCheck.IsChecked == true;
        if (int.TryParse(ProbeMinutesBox.Text.Trim(), out var probe) && probe > 0) att.ProbeMinutes = probe;
        if (int.TryParse(ProbeTimeoutBox.Text.Trim(), out var ms) && ms >= 200) att.ProbeTimeoutMs = ms;
        att.ConnectionString = AttConnBox.Text.Trim();
        att.CollectTimes = CollectSchedule.Normalize(_collectTimes);

        var shiftStart = Services.AttendanceService.ParseClock(ShiftStartBox.Text, 8 * 60);
        var shiftEnd = Services.AttendanceService.ParseClock(ShiftEndBox.Text, 17 * 60 + 30);
        att.ShiftStart = $"{shiftStart / 60:00}:{shiftStart % 60:00}";
        att.ShiftEnd = $"{shiftEnd / 60:00}:{shiftEnd % 60:00}";
        ShiftStartBox.Text = att.ShiftStart;
        ShiftEndBox.Text = att.ShiftEnd;
        if (int.TryParse(GraceBox.Text.Trim(), out var grace) && grace >= 0 && grace <= 120) att.GraceMinutes = grace;
        att.AutoProcess = AutoProcessCheck.IsChecked == true;
        if (int.TryParse(ProcessDaysBox.Text.Trim(), out var days) && days >= 1 && days <= 31) att.ProcessDays = days;

        var devices = new List<AttDevice>();
        foreach (var line in DeviceBox.Text.Replace("\r", "").Split('\n'))
        {
            var raw = line.Trim();
            if (raw.Length == 0 || raw.StartsWith("#")) continue;

            var parts = raw.Split(',').Select(p => p.Trim()).ToArray();
            var ip = parts[0];
            if (ip.Length == 0) continue;

            devices.Add(new AttDevice
            {
                Ip = ip,
                Name = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : ip,
                SourceId = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : (devices.Count + 1).ToString(),
                Location = parts.Length > 3 ? parts[3] : ""
            });
        }
        att.Devices = devices.Count > 0 ? devices : att.Devices;

        att.SyncScript = SyncScriptBox.Text.Trim();
        att.SyncNode = SyncNodeBox.Text.Trim();
        if (int.TryParse(SyncTimeoutBox.Text.Trim(), out var syncSec) && syncSec >= 30 && syncSec <= 3600)
            att.SyncTimeoutSeconds = syncSec;
        SyncTimeoutBox.Text = att.SyncTimeoutSeconds.ToString();
    }

    // ---------- 定时采集时间点 ----------

    private List<string> _collectTimes = new();

    private void RenderTimes()
    {
        _collectTimes = CollectSchedule.Normalize(_collectTimes);
        TimeChips.Children.Clear();

        foreach (var t in _collectTimes)
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = (Brush)FindResource("AccentSoft"),
                BorderBrush = (Brush)FindResource("Border"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 5, 6, 5),
                Margin = new Thickness(0, 0, 8, 8),
                Tag = t,
                ToolTip = "点右侧 × 删掉这个时间点"
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = t,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = (Brush)FindResource("Accent"),
                VerticalAlignment = VerticalAlignment.Center
            });

            var close = new Button
            {
                Content = "×",
                Tag = t,
                Style = (Style)FindResource("ChipClose"),
                ToolTip = "删掉 " + t
            };
            AutomationProperties.SetName(close, "删除 " + t);
            close.Click += RemoveTime_Click;
            row.Children.Add(close);

            chip.Child = row;
            TimeChips.Children.Add(chip);
        }

        if (_collectTimes.Count == 0)
            TimeChips.Children.Add(new TextBlock
            {
                Text = "还没有时间点，下面加一个，或点「套用推荐 4 次」。",
                Style = (Style)FindResource("Hint")
            });

        ValidateTimes(out _);
    }

    /// <summary>按规则校验并刷新提示文字；返回是否合规。</summary>
    private bool ValidateTimes(out string message)
    {
        var times = CollectSchedule.Normalize(_collectTimes);
        var (ok, msg) = CollectSchedule.Validate(times);
        message = msg;

        TimeCountText.Text = ok
            ? $"{times.Count} 个 · 合规"
            : $"{times.Count} 个 / 至少 {CollectSchedule.MinPoints} 个";

        if (ok)
        {
            var next = CollectSchedule.Next(DateTime.Now, times);
            TimeRuleText.Text = $"合规：{times.Count} 个时间点，相邻间隔都 ≥ {CollectSchedule.MinGapMinutes} 分钟。下次 {next:HH:mm} 自动采集。";
        }
        else
        {
            TimeRuleText.Text = msg;
        }
        TimeRuleText.Foreground = (Brush)FindResource(ok ? "TextMuted" : "Danger");
        return ok;
    }

    private void NewTimeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (NewTimePlaceholder is null) return;
        NewTimePlaceholder.Visibility = string.IsNullOrEmpty(NewTimeBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void AddTime_Click(object sender, RoutedEventArgs e)
    {
        var raw = NewTimeBox.Text.Trim();
        if (raw.Length == 0)
        {
            TimeRuleText.Foreground = (Brush)FindResource("Danger");
            TimeRuleText.Text = "先在左边填一个时间，例如 18:30。";
            NewTimeBox.Focus();
            return;
        }

        if (CollectSchedule.Parse(raw) is not { } minutes)
        {
            TimeRuleText.Foreground = (Brush)FindResource("Danger");
            TimeRuleText.Text = $"「{raw}」不像时间，写成 18:30 或 1830 都行。";
            NewTimeBox.SelectAll();
            NewTimeBox.Focus();
            return;
        }

        var t = CollectSchedule.Format(minutes);
        if (_collectTimes.Contains(t))
        {
            TimeRuleText.Foreground = (Brush)FindResource("Danger");
            TimeRuleText.Text = $"{t} 已经在清单里了。";
            NewTimeBox.SelectAll();
            NewTimeBox.Focus();
            return;
        }

        _collectTimes.Add(t);
        NewTimeBox.Text = "";
        RenderTimes();
        NewTimeBox.Focus();
    }

    private void SuggestTime_Click(object sender, RoutedEventArgs e)
    {
        _collectTimes = CollectSchedule.Normalize(CollectSchedule.Default);
        RenderTimes();
    }

    private void RemoveTime_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string t) return;
        if (!_collectTimes.Remove(t)) return;

        RenderTimes();

        // 删完还剩几个：给个明确回执；已经不合规时留着红色的规则提示，别被这条盖掉
        if (ValidateTimes(out _))
        {
            TimeRuleText.Text = $"已删掉 {t}，现在 {_collectTimes.Count} 个时间点。";
            TimeRuleText.Foreground = (Brush)FindResource("TextMuted");
        }
    }

    // ---------- 接口与网页 ----------

    private void LoadWeb()
    {
        var w = _config.Web;
        WebEnabledCheck.IsChecked = w.Enabled;
        WebPortBox.Text = w.Port.ToString();
        PortFixedCheck.IsChecked = w.PortFixed;
        McpCheck.IsChecked = w.McpEnabled;
        OtCheck.IsChecked = w.OvertimeEnabled;
        OtConnBox.Text = w.OvertimeConnectionString;

        // 老配置里只有一个令牌（Web.McpToken）：搬进清单，免得界面上看不到、以为丢了
        if (w.McpTokens.Count == 0 && !string.IsNullOrWhiteSpace(w.McpToken))
        {
            w.McpTokens.Add(new McpTokenEntry
            {
                Name = "默认令牌（旧）",
                Token = w.McpToken.Trim(),
                Created = "迁移于 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            });
            w.McpToken = "";
        }
        RenderTokens();

        var att = _config.Attendance;
        ShowPopupCheck.IsChecked = att.ShowCollectPopup;
        PopupScheduledCheck.IsChecked = att.PopupOnScheduledToo;
        HrLauncherBox.Text = att.HrLauncher;
        HrProcBox.Text = att.HrProcessName;
        HrTitleBox.Text = att.HrFormTitle;
        HrClassBox.Text = att.HrFormClass;
    }

    private void SaveWeb()
    {
        var w = _config.Web;
        w.Enabled = WebEnabledCheck.IsChecked == true;
        if (int.TryParse(WebPortBox.Text.Trim(), out var port) && port >= 1024 && port <= 65535) w.Port = port;
        w.PortFixed = PortFixedCheck.IsChecked == true;
        w.McpEnabled = McpCheck.IsChecked == true;
        // 令牌只走清单；旧单令牌字段保持空，避免两份同时生效
        w.McpToken = "";
        w.OvertimeEnabled = OtCheck.IsChecked == true;
        w.OvertimeConnectionString = OtConnBox.Text.Trim();

        var att = _config.Attendance;
        att.ShowCollectPopup = ShowPopupCheck.IsChecked == true;
        att.PopupOnScheduledToo = PopupScheduledCheck.IsChecked == true;
        var launcher = HrLauncherBox.Text.Trim();
        if (launcher.Length > 0) att.HrLauncher = launcher;
        var proc = HrProcBox.Text.Trim();
        if (proc.Length > 0) att.HrProcessName = proc;
        var title = HrTitleBox.Text.Trim();
        if (title.Length > 0) att.HrFormTitle = title;
        var cls = HrClassBox.Text.Trim();
        if (cls.Length > 0) att.HrFormClass = cls;
    }

    // ---------- 访问令牌（一个客户端一把） ----------

    private void RenderTokens()
    {
        var list = _config.Web.McpTokens.Select(t => new
        {
            t.Name,
            t.Token,
            t.Created,
            Mask = WebHostService.MaskToken(t.Token)
        }).ToList();

        TokenList.ItemsSource = null;
        TokenList.ItemsSource = list;

        var empty = list.Count == 0;
        TokenEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        TokenCountText.Text = empty ? "" : $"共 {list.Count} 把";
        TokenState.Text = empty
            ? "不校验 · 局域网内任何客户端都能调"
            : "已开启 · 请求头要带 Authorization: Bearer <令牌>";
        TokenState.Foreground = (Brush)FindResource(empty ? "TextMuted" : "Success");
    }

    private void GenToken_Click(object sender, RoutedEventArgs e)
    {
        var name = NewTokenNameBox.Text.Trim();
        if (name.Length == 0) name = $"令牌 {_config.Web.McpTokens.Count + 1}";

        if (_config.Web.McpTokens.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show($"已经有一把叫「{name}」的令牌了，换个名字吧（例如 {name}-2）。",
                "名字重复", MessageBoxButton.OK, MessageBoxImage.Information);
            NewTokenNameBox.SelectAll();
            NewTokenNameBox.Focus();
            return;
        }

        var entry = new McpTokenEntry
        {
            Name = name,
            Token = WebHostService.NewToken(),
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
        };
        _config.Web.McpTokens.Add(entry);
        _config.Web.McpToken = "";
        NewTokenNameBox.Text = "";
        RenderTokens();

        try { Clipboard.SetText(entry.Token); }
        catch { /* 剪贴板被别的程序占着就算了，行里的「复制」还能补 */ }

        TokenFootHint.Foreground = (Brush)FindResource("Success");
        TokenFootHint.Text = $"已生成「{name}」并复制到剪贴板；点「保存」后服务自动重启，这把令牌立刻生效。";
        McpCheck.IsChecked = true;
    }

    private static string RowToken(object? dataContext)
        => dataContext?.GetType().GetProperty("Token")?.GetValue(dataContext)?.ToString() ?? "";

    private static string RowName(object? dataContext)
        => dataContext?.GetType().GetProperty("Name")?.GetValue(dataContext)?.ToString() ?? "";

    private void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        var token = RowToken((sender as FrameworkElement)?.DataContext);
        if (token.Length == 0) return;
        try { Clipboard.SetText(token); }
        catch (Exception ex)
        {
            MessageBox.Show("复制失败：" + ex.Message, "剪贴板", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        TokenFootHint.Foreground = (Brush)FindResource("Success");
        TokenFootHint.Text = $"已复制「{RowName((sender as FrameworkElement)?.DataContext)}」的全文（{token.Length} 位）。";
    }

    private void ResetToken_Click(object sender, RoutedEventArgs e)
    {
        var dc = (sender as FrameworkElement)?.DataContext;
        var token = RowToken(dc);
        var entry = _config.Web.McpTokens.FirstOrDefault(t => t.Token == token);
        if (entry is null) return;

        var answer = MessageBox.Show($"把「{entry.Name}」的令牌换成新的？旧的立刻失效，用它的客户端要重新填。",
            "重置令牌", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;

        entry.Token = WebHostService.NewToken();
        entry.Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        RenderTokens();
        try { Clipboard.SetText(entry.Token); } catch { }

        TokenFootHint.Foreground = (Brush)FindResource("Success");
        TokenFootHint.Text = $"「{entry.Name}」已换新并复制到剪贴板；点「保存」后旧的立刻失效。";
    }

    private void DelToken_Click(object sender, RoutedEventArgs e)
    {
        var dc = (sender as FrameworkElement)?.DataContext;
        var token = RowToken(dc);
        var entry = _config.Web.McpTokens.FirstOrDefault(t => t.Token == token);
        if (entry is null) return;

        var answer = MessageBox.Show($"删掉「{entry.Name}」？用这把令牌的客户端马上调不通。",
            "删除令牌", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;

        _config.Web.McpTokens.Remove(entry);
        RenderTokens();

        TokenFootHint.Foreground = (Brush)FindResource("TextMuted");
        TokenFootHint.Text = _config.Web.McpTokens.Count == 0
            ? "令牌删光了：点「保存」后局域网内谁都能调（只建议本机这样用）。"
            : $"已删掉「{entry.Name}」；点「保存」后生效。";
    }

    private void BrowseHr_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选 HR 客户端的启动器（oclient.exe）",
            Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) HrLauncherBox.Text = dlg.FileName;
    }

    private void BrowseSync_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选设备直采脚本（zk_sync.js）",
            Filter = "脚本 (*.js)|*.js|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) SyncScriptBox.Text = dlg.FileName;
    }
}

/// <summary>语句列表里的一行。</summary>
public sealed class TaskRow
{
    public TaskRow(MaintenanceTask task) => Task = task;

    public MaintenanceTask Task { get; }

    public string Display => $"{Label(Task.Action)} · {Task.Name}";

    public override string ToString() => Display;

    private static string Label(string action) => action switch
    {
        "Delete" => "删除",
        "Replace" => "替换",
        _ => "其他"
    };
}

