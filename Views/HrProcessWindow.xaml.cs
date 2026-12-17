using System.Windows;
using System.Windows.Media;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>「处理」的后台版：先把计划摆出来（谁缺、补成什么样），确认后写进 timer_list。</summary>
public partial class HrProcessWindow : Window
{
    private readonly AppConfig _config;
    private readonly HrProcessService.Plan _plan;
    private readonly Action<string>? _log;

    public sealed class RowVm
    {
        public string EmpId { get; init; } = "";
        public string Name { get; init; } = "";
        public string DeptId { get; init; } = "";
        public string Span { get; init; } = "";
        public string Hours { get; init; } = "";
        public string Late { get; init; } = "";
        public string Early { get; init; } = "";
        public string Flag { get; init; } = "";
        public Brush FlagBrush { get; init; } = Brushes.Gray;
    }

    public HrProcessWindow(AppConfig config, HrProcessService.Plan plan, Action<string>? log = null)
    {
        InitializeComponent();
        _config = config;
        _plan = plan;
        _log = log;

        var day = plan.Day.Length == 8
            ? $"{plan.Day[..4]}-{plan.Day.Substring(4, 2)}-{plan.Day.Substring(6, 2)}"
            : plan.Day;
        SubText.Text = $"{day} · 班次：{plan.ClassName}";

        PunchValue.Text = plan.PunchCount.ToString("N0");
        TodoValue.Text = plan.ToWrite.ToString("N0");
        DoneValue.Text = plan.Skipped.ToString("N0");
        PunchHint.Text = plan.Finalized ? "按打卡正本折" : "还没结账，只算已打的卡";
        TodoHint.Text = plan.ToWrite == 0 ? "都已在台账里" : (plan.Finalized ? "这次可以补" : "打卡了但台账里没有");
        DoneHint.Text = plan.Skipped == 0
            ? "还没人进台账"
            : $"本工具 {plan.Owned:N0} / HR {plan.HrCount:N0}" + (plan.HrCount > 0 ? "（HR 的不动）" : "（都能重算）");

        HowText.Text = plan.Error != ""
            ? plan.Error
            : (plan.Finalized
                ? "规则按 HR 的口径来：打卡按顺序配成上/下班，每段封顶为段时长；整段没卡记缺勤；首卡晚于上班算迟到、末卡早于下班算早退。"
                : $"这一天还没结账（今天要到 20:00 之后才算缺勤），现在只把已打的卡折出来：多数人只有上班卡，所以工时先显示 0、上下班显示「08:00-…」，下班打了卡再重算一次就有了。") +
              " 右边「状态」：待补 = 台账里没有；本工具写过 = 早上写过、这次按现在的卡重算；HR xx′ = 和 HR 差几分钟（可以只看不写）。";

        var accent = (Brush)FindResource("Accent");
        var ok = (Brush)FindResource("Success");
        var warn = (Brush)FindResource("Warn");

        PlanList.ItemsSource = plan.Rows.Select(r =>
        {
            var hrMin = int.TryParse(r.ExistingTotal, out var m) ? m : -1;
            var same = r.Exists && hrMin == r.Total;
            // 只有上班卡、还没下班：显示「08:00-…」，别整列变成「—」让人以为没打卡
            var pendingOut = !r.AbsentRow && r.On1 != "" && r.Off1 == "" && r.Off2 == "";
            return new RowVm
            {
                EmpId = r.EmpId,
                Name = r.Name,
                DeptId = r.DeptId,
                Span = r.AbsentRow ? "—" : (pendingOut ? $"{Hm(r.On1)}-…" : r.Span),
                Hours = pendingOut ? "…" : (r.Total / 60d).ToString("0.00"),
                Late = r.Late > 0 ? r.Late + "′" : "",
                Early = r.Early > 0 ? r.Early + "′" : "",
                Flag = !r.Exists
                    ? (r.AbsentRow ? "补缺勤" : "待补")
                    : r.ExistingBy == "dm"
                        ? (pendingOut ? "本工具写过·未下班" : "本工具写过")
                        : same ? "HR 一致" : $"HR {hrMin}′",
                FlagBrush = !r.Exists ? ok : r.ExistingBy == "dm" ? accent : same ? ok : warn
            };
        }).ToList();

        EmptyHint.Visibility = plan.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyButton.IsEnabled = plan.Rows.Count(r => !r.Exists || r.ExistingOwn) > 0 || plan.Skipped > 0;

        if (plan.Error != "")
        {
            ApplyButton.IsEnabled = false;
            OverwriteCheck.IsEnabled = false;
        }
    }

    /// <summary>台账时刻 HHMMSS → 07:48。</summary>
    private static string Hm(string raw) =>
        raw.Length >= 4 ? $"{raw[..2]}:{raw.Substring(2, 2)}" : raw;

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        var overwrite = OverwriteCheck.IsChecked == true;
        var todo = _plan.Rows.Count(r => !r.Exists || overwrite || r.ExistingOwn);
        if (todo == 0)
        {
            MessageBox.Show(this, "没有要写的行。", "处理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var ask = overwrite
            ? $"会覆盖 {todo:N0} 个人今天在 timer_list 里的行（含 HR 已经处理过的），确定继续？"
            : $"把 {todo:N0} 个人写进 timer_list（本工具写过的重算覆盖，HR 已有的不动），确定继续？";
        if (MessageBox.Show(this, ask, "写入台账", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        ApplyButton.IsEnabled = false;
        ApplyButton.Content = "正在写…";
        try
        {
            var res = await HrProcessService.ApplyAsync(_config, _plan.Day, _plan.Rows, overwrite, CancellationToken.None);
            _log?.Invoke("[处理] " + res.Summary);
            MessageBox.Show(this, res.Summary, "写入台账",
                MessageBoxButton.OK, res.Error == "" && res.Failed == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            _log?.Invoke("[处理] 写入失败：" + ex.Message);
            MessageBox.Show(this, "写入失败：" + ex.Message, "处理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ApplyButton.IsEnabled = true;
            ApplyButton.Content = "写入台账";
        }
    }

    private void OpenHr_Click(object sender, RoutedEventArgs e)
    {
        var r = HrBridgeService.BringUpProcessWindow(_config);
        _log?.Invoke("[处理] " + r.Message.Replace("\n", " "));
        MessageBox.Show(this, r.Message, "打开 HR", MessageBoxButton.OK,
            r.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void Rollback_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (MessageBox.Show(this, $"把 {_plan.Day} 本工具写过（create_user_id = dm）的台账行删掉？", "撤销",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        var n = await HrProcessService.RollbackAsync(_config, _plan.Day, CancellationToken.None);
        _log?.Invoke($"[处理] 撤销 {n} 行（{_plan.Day}）");
        MessageBox.Show(this, n < 0 ? "没配置考勤数据库连接。" : $"已撤销 {n:N0} 行。", "撤销",
            MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
