using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>
/// 日账页（一级菜单）：直接查 HR 的 timer_list，看某段日期里谁落了账、缺勤多少、是本工具补的还是 HR 处理的。
/// 只读，不写 HR 任何表。
/// </summary>
public partial class LedgerView : UserControl
{
    private AppConfig? _config;
    private LogService? _log;
    private bool _loadedOnce;
    private bool _busy;
    private bool _badOnly;
    private List<LedgerVm> _rows = new();
    private List<LedgerVm> _all = new();

    public LedgerView()
    {
        InitializeComponent();
        var today = DateTime.Today;
        FromPicker.SelectedDate = today.AddDays(-6);
        ToPicker.SelectedDate = today;
        ApplyBadOnlyVisual();
    }

    /// <summary>由主窗口注入配置与日志。</summary>
    public void Attach(AppConfig config, LogService log)    {
        _config = config;
        _log = log;
        _loadedOnce = false;
        DeptCombo.ItemsSource = null;
    }

    /// <summary>切到本页时调用：首次进来拉部门 + 查一次。</summary>
    public async Task ActivateAsync()
    {
        if (_config is null) return;
        if (_loadedOnce) return;
        _loadedOnce = true;
        await LoadDeptsAsync();
        await QueryAsync();
    }

    /// <summary>查到多少行：主窗口拿去写在左导航「日账」上的小徽标。</summary>
    public event Action<int>? Counted;

    /// <summary>外部（定时日账跑完）让本页重查。</summary>
    public Task ReloadAsync() => QueryAsync();

    // ---------- 部门 ----------

    public sealed class DeptItem
    {
        public string Id { get; init; } = "";
        public string Text { get; init; } = "";
    }

    private async Task LoadDeptsAsync()
    {
        if (_config is null) return;
        var cs = AttendanceService.ResolveConnectionString(_config);
        var items = new List<DeptItem> { new() { Id = "", Text = "全部部门" } };
        try
        {
            if (!string.IsNullOrWhiteSpace(cs))
            {
                var depts = await OvertimeService.ActiveByDeptAsync(cs, CancellationToken.None);
                items.AddRange(depts.Select(d => new DeptItem
                {
                    Id = d.DeptId,
                    Text = $"{d.DeptName}（{d.Count}）"
                }));
            }
        }
        catch (Exception ex)
        {
            PushStatus("读部门失败：" + ex.Message);
        }

        var keep = (DeptCombo.SelectedItem as DeptItem)?.Id ?? "";
        DeptCombo.ItemsSource = items;
        DeptCombo.SelectedIndex = Math.Max(0, items.FindIndex(x => x.Id == keep));
    }

    // ---------- 查询 ----------

    private async void Query_Click(object sender, RoutedEventArgs e) => await QueryAsync();

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await QueryAsync();

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = QueryAsync();
    }

    /// <summary>班次管理：一天分几段、每段几点、窗口多少分钟；改完回来重查一次（判定口径变了）。</summary>
    private async void Shifts_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        try
        {
            var win = new ShiftWindow(_config, _log)
            {
                Owner = Window.GetWindow(this)
            };
            win.ShowDialog();
            if (win.Changed)
            {
                PushStatus("班次有改动：日账里已有结果不会自动变，需要重新跑一次「考勤 → 处理日账」");
                await QueryAsync();
            }
        }
        catch (Exception ex)
        {
            PushStatus("打开班次管理失败：" + ex.Message);
        }
    }

    /// <summary>节假日维护：国假 3 倍那天要在这里登记，不然只能按周六周日 2 倍算。</summary>
    private async void Holidays_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        try
        {
            var win = new HolidayWindow(_config, _log) { Owner = Window.GetWindow(this) };
            win.ShowDialog();
            if (win.Changed) await QueryAsync();
        }
        catch (Exception ex)
        {
            PushStatus("打开节假日失败：" + ex.Message);
        }
    }

    private async void QuickToday_Click(object sender, RoutedEventArgs e)
    {
        var t = DateTime.Today;
        FromPicker.SelectedDate = t;
        ToPicker.SelectedDate = t;
        await QueryAsync();
    }

    private async void QuickWeek_Click(object sender, RoutedEventArgs e)
    {
        var t = DateTime.Today;
        FromPicker.SelectedDate = t.AddDays(-6);
        ToPicker.SelectedDate = t;
        await QueryAsync();
    }

    private async void QuickMonth_Click(object sender, RoutedEventArgs e)
    {
        var t = DateTime.Today;
        FromPicker.SelectedDate = new DateTime(t.Year, t.Month, 1);
        ToPicker.SelectedDate = t;
        await QueryAsync();
    }

    private void BadOnly_Click(object sender, RoutedEventArgs e)
    {
        _badOnly = !_badOnly;
        ApplyBadOnlyVisual();
        Render();
    }

    private void ApplyBadOnlyVisual()
    {
        BadOnlyButton.Content = _badOnly ? "显示全部" : "只看缺勤";
        if (_badOnly)
        {
            BadOnlyButton.Background = (Brush)FindResource("AccentSoft");
            BadOnlyButton.Foreground = (Brush)FindResource("Accent");
        }
        else
        {
            // 交回样式管，hover/按下反馈才不会被本地值按住
            BadOnlyButton.ClearValue(Control.BackgroundProperty);
            BadOnlyButton.ClearValue(Control.ForegroundProperty);
        }
    }

    public sealed class LedgerVm
    {
        public string Day { get; init; } = "";
        public string EmpId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Dept { get; init; } = "";
        public string On1 { get; init; } = "";
        public string Off1 { get; init; } = "";
        public string On2 { get; init; } = "";
        public string Off2 { get; init; } = "";
        public string On3 { get; init; } = "";
        public string Off3 { get; init; } = "";
        public string Cls { get; init; } = "";
        public string CardsText { get; init; } = "";
        public string TotalText { get; init; } = "";
        /// <summary>平日 8 小时以内的正班小时；周末/国假整天记加班，这里是「—」。</summary>
        public string RegularText { get; init; } = "—";
        /// <summary>加班小时（平日超 8 小时的部分、周六周日全天、国假全天）。</summary>
        public string OtText { get; init; } = "—";
        /// <summary>加班倍率：×1.5 平日 / ×2 周末 / ×3 国假。</summary>
        public string FactorText { get; init; } = "—";
        public string LateText { get; init; } = "";
        public string EarlyText { get; init; } = "";
        public string AbsentText { get; init; } = "";
        public string Result { get; init; } = "";
        public string ResultText { get; init; } = "";
        public string ByText { get; init; } = "";
        public bool IsInShift { get; init; }
    }

    private async Task QueryAsync()
    {
        if (_config is null || _busy) return;

        var from = FromPicker.SelectedDate ?? DateTime.Today;
        var to = ToPicker.SelectedDate ?? DateTime.Today;
        if (from > to) (from, to) = (to, from);
        var deptId = (DeptCombo.SelectedItem as DeptItem)?.Id ?? "";
        var keyword = SearchBox.Text.Trim();

        _busy = true;
        QueryButton.IsEnabled = false;
        PushStatus($"正在查 {from:MM-dd}~{to:MM-dd} …");
        try
        {
            var rows = await HrProcessService.LedgerRangeAsync(_config, from.ToString("yyyyMMdd"),
                to.ToString("yyyyMMdd"), deptId, keyword, 3000, CancellationToken.None);

            var todayKey = DateTime.Today.ToString("yyyy-MM-dd");
            bool InShift(HrProcessService.LedgerRow r) =>
                r.Day == todayKey && r.On1 != "—" && r.Off1 == "—" && r.Off2 == "—" && r.Off3 == "—"
                && r.Absent == 0 && r.Result != "C";

            // 正班/加班拆分要按日期算（平日 8h 正班、周六周日 2 倍、国假 3 倍），先把区间的节假日读进来
            var holidays = await WageService.RangeAsync(
                AttendanceService.ResolveConnectionString(_config),
                from.ToString("yyyyMMdd"), to.ToString("yyyyMMdd"), CancellationToken.None);

            _all = rows.Select(r =>
            {
                var split = SplitOf(r.Total, r.Day, holidays);
                var live = InShift(r);
                return new LedgerVm
                {
                    Day = r.Day,
                    EmpId = r.EmpId,
                    Name = r.Name,
                    Dept = r.Dept,
                    On1 = r.On1,
                    Off1 = live ? "…" : r.Off1,
                    On2 = r.On2,
                    Off2 = r.Off2,
                    On3 = r.On3,
                    Off3 = r.Off3,
                    Cls = r.Cls == "" ? "—" : r.Cls,
                    CardsText = r.CardsText,
                    TotalText = live ? "…" : r.Total > 0 ? (r.Total / 60d).ToString("0.00") : "—",
                    RegularText = live ? "…" : split.RegularText,
                    OtText = live ? "…" : split.OtText,
                    FactorText = live ? "…" : split.FactorText,
                    LateText = r.Late > 0 ? r.Late + "′" : "",
                    EarlyText = r.Early > 0 ? r.Early + "′" : "",
                    AbsentText = r.Absent > 0 ? r.Absent + "′" : "",
                    Result = r.Result,
                    ResultText = live ? "在班" : ResultText(r.Result),
                    ByText = ByText(r.By),
                    IsInShift = live
                };
            }).ToList();

            Render();
            PushStatus(string.Format("{0:MM-dd}~{1:MM-dd} 查询完成：{2:N0} 行", from, to, _all.Count));
        }
        catch (Exception ex)
        {
            PushStatus("查日账失败：" + ex.Message);
            _log?.Write("[日账] 查询失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            QueryButton.IsEnabled = true;
        }
    }

    /// <summary>一天的实际出勤拆正班/加班：平日 8h 以内正班、超出 1.5 倍；周六周日整天 2 倍；国假 3 倍。</summary>
    private static WageService.PaySplit SplitOf(int totalMin, string day, Dictionary<string, WageService.Holiday> hol)
    {
        if (totalMin <= 0) return new WageService.PaySplit(0, 0, 1.5);
        var key = day.Replace("-", "");
        if (!DateTime.TryParseExact(key, "yyyyMMdd", null,
                System.Globalization.DateTimeStyles.None, out var d))
            return new WageService.PaySplit(0, 0, 1.5);
        hol.TryGetValue(key, out var h);
        return WageService.Split(totalMin, d, h);
    }

    private static string ResultText(string r) => r switch    {
        "C" => "缺勤",
        "A" => "迟到",
        "B" => "早退",
        "D" => "加班",
        "E" => "请假",
        "F" => "出差",
        "G" => "调休",
        "H" => "国假",
        "J" => "年假/调休",
        "" => "正常",
        _ => r
    };

    private static string ByText(string by) => by switch
    {
        "dm" => "本工具补",
        "auto" => "HR 处理",
        "" => "未知",
        _ => by
    };

    private void Render()
    {
        _rows = _badOnly ? _all.Where(r => r.Result == "C").ToList() : _all;
        LedgerGrid.ItemsSource = _rows;
        Counted?.Invoke(_all.Count);

        var persons = _all.Select(r => r.EmpId).Distinct().Count();
        var hours = _all.Sum(r => Text2Int(r.TotalText)) / 60d;
        var regular = _all.Sum(r => Text2Int(r.RegularText)) / 60d;
        var ot = _all.Sum(r => Text2Int(r.OtText)) / 60d;
        var absent = _all.Count(r => r.Result == "C");
        var dm = _all.Count(r => r.ByText == "本工具补");
        var hr = _all.Count(r => r.ByText == "HR 处理");
        var inShift = _all.Count(r => r.IsInShift);

        StatsText.Text = $"{_all.Count:N0} 行 · {persons:N0} 人 · 出勤合计 {hours:N1} h" +
                         $"（正班 {regular:N1} h / 加班 {ot:N1} h）" +
                         (inShift > 0 ? $" · 在班未下班 {inShift:N0} 人" : "") +
                         (_badOnly ? $"  （筛后 {_rows.Count:N0} 行）" : "");
        CountText.Text = _rows.Count == _all.Count
            ? "明细 " + _rows.Count.ToString("N0") + " 行"
            : $"明细 {_rows.Count:N0} / {_all.Count:N0} 行";
        DmChip.Text = $"本工具补 {dm:N0}";
        HrChip.Text = $"HR 处理 {hr:N0}";
        AbsentChip.Text = $"缺勤 {absent:N0}";

        if (_all.Count == 0)
            HintText.Text = "这几天 timer_list 是空的：旧系统「打卡记录日常处理」没跑，或本工具的自动日账被关了（设置 → 考勤与采集）";
        else
            HintText.Text = "旧系统看不到时：先去掉「计算结果」的勾再点刷新，仍为空就重开客户端（它读中间层缓存）";
    }

    private static int Text2Int(string s) =>
        double.TryParse(s, out var v) ? (int)Math.Round(v * 60) : 0;

    // ---------- 导出 ----------

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0)
        {
            PushStatus("没有可导出的行，先查询一次");
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"日账_{DateTime.Now:yyyyMMdd_HHmm}.csv",
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("日期,工号,姓名,部门,班次,上班1,下班1,上班2,下班2,上班3,下班3,卡(有效/全部),出勤(h),正班(h),加班(h),倍率,迟到,早退,缺勤,状态,谁写的");
            foreach (var r in _rows)
                sb.AppendLine(string.Join(",", new[]
                {
                    r.Day, r.EmpId, r.Name, r.Dept, r.Cls, r.On1, r.Off1, r.On2, r.Off2, r.On3, r.Off3,
                    r.CardsText,
                    r.TotalText, r.RegularText, r.OtText, r.FactorText,
                    r.LateText, r.EarlyText, r.AbsentText, r.ResultText, r.ByText
                }.Select(Csv)));

            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            PushStatus($"已导出 {_rows.Count:N0} 行：{dlg.FileName}");
            _log?.Write("[日账] 导出 CSV：" + dlg.FileName);
        }
        catch (Exception ex)
        {
            PushStatus("导出失败：" + ex.Message);
        }
    }

    private static string Csv(string s) =>
        s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    // ---------- 状态 ----------

    private void PushStatus(string text)
    {
        StatusText.Text = $"{DateTime.Now:HH:mm:ss} {text}";
    }
}
