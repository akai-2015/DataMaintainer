using System.Windows;
using System.Windows.Media;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>采集成功后弹这个：逐台交代每台考勤机采到多少条、比上次多多少。</summary>
public partial class CollectDoneWindow : Window
{
    /// <summary>用户点了「去 HR 处理」。</summary>
    public bool WantHrProcess { get; private set; }

    public CollectDoneWindow(AttendanceService.CollectOutcome outcome, bool scheduled)
    {
        InitializeComponent();

        var devices = outcome.Devices;
        var today = devices.Sum(d => d.Today);
        var added = devices.Sum(d => d.Delta);
        var online = outcome.Probes.Count(x => x.Online);
        var total = outcome.Probes.Count;

        SubText.Text = $"{DateTime.Now:HH:mm:ss} · {(scheduled ? "定时采集" : "手动采集")} · " +
                       $"设备在线 {online}/{total}";

        var syncNote = outcome.SyncRan
            ? (outcome.SyncOk ? $"；已直采（{outcome.SyncSummary}）" : $"；直采失败（{outcome.SyncSummary}）")
            : "";

        TotalText.Text = (devices.Count == 0
            ? $"在线 {online}/{total}；今日打卡正本 {outcome.Today:N0} 条"
            : $"今日 {devices.Count} 台机合计 {today:N0} 条，本次新增 {added:N0} 条；近 7 天打卡正本 {outcome.Week:N0} 条") + syncNote;

        DeviceList.ItemsSource = devices.Select(d => new
        {
            d.Name,
            Detail = d.Online
                ? $"{d.Ip}:4370 · {d.Location} · 源 {d.SourceId} · 近 7 天 {d.Week:N0} 条"
                : $"{d.Ip}:4370 · {d.Location} · 离线：{d.Error}",
            TodayText = d.HasData ? $"{d.Today:N0} 条" : "0 条",
            DeltaText = d.Delta > 0 ? $"+{d.Delta:N0}" : "0",
            LastText = d.Online ? d.LastText : "离线",
            DotBrush = new SolidColorBrush(d.Online
                ? (d.HasData ? Color.FromRgb(0x0E, 0x9F, 0x6E) : Color.FromRgb(0x94, 0xA3, 0xB8))
                : Color.FromRgb(0xDC, 0x26, 0x26)),
            DeltaBg = (Brush)FindResource(d.Delta > 0 ? "SuccessSoft" : "AccentSoft"),
            DeltaFg = (Brush)FindResource(d.Delta > 0 ? "Success" : "TextMuted")
        }).ToList();

        FootText.Text = outcome.DbOk
            ? "打卡数据由 HR 的采集程序写进库，本工具只读核对，不重复搬运；处理（生成日台帐）在 HR 客户端里做。"
            : $"打卡条数没读到：{outcome.DbError}";

        if (!string.IsNullOrWhiteSpace(outcome.Diagnosis))
        {
            DiagBorder.Visibility = Visibility.Visible;
            DiagText.Text = outcome.Diagnosis;
        }

        StampText.Text = $"记录：{outcome.Run.Message}";
    }

    private void GoHr_Click(object sender, RoutedEventArgs e)
    {
        WantHrProcess = true;
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
