using System.Windows;
using System.Windows.Media;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>「处理」之后的对账小窗：我们算的人数 vs HR 日台帐，谁还没进台账一眼看清。</summary>
public partial class HrProcessWindow : Window
{
    private readonly AppConfig _config;

    public HrProcessWindow(AppConfig config, HrBridgeService.ReconcileResult rec)
    {
        InitializeComponent();
        _config = config;
        Render(rec);
    }

    private void Render(HrBridgeService.ReconcileResult rec)
    {
        SubText.Text = $"对账日期 {FormatDay(rec.Day)} · {DateTime.Now:HH:mm:ss}"
                       + (string.IsNullOrWhiteSpace(rec.LastProcess) ? "" : $" · 最近一次处理 {rec.LastProcess}");

        OurValue.Text = rec.OurPersons.ToString("N0");
        HrValue.Text = rec.HrRows.ToString("N0");
        MissValue.Text = rec.Error != "" ? "—" : rec.Missing.Count.ToString("N0");
        MissValue.Foreground = (Brush)FindResource(rec.Missing.Count == 0 ? "Success" : "Danger");
        HrHint.Text = string.IsNullOrWhiteSpace(rec.LastProcess) ? "timer_list" : "最近 " + rec.LastProcess;

        if (rec.Error != "")
        {
            NoteText.Text = rec.Error;
            MissTitle.Visibility = Visibility.Collapsed;
            MissBox.Visibility = Visibility.Collapsed;
            return;
        }

        if (rec.Missing.Count == 0)
        {
            MissTitle.Visibility = Visibility.Collapsed;
            MissBox.Visibility = Visibility.Collapsed;
            NoteText.Text = "名单对得上：HR 日台帐里已经覆盖了我们算出的所有人。确认无误就去入账。";
            return;
        }

        MissTitle.Visibility = Visibility.Visible;
        MissBox.Visibility = Visibility.Visible;
        MissText.Text = string.Join("、", rec.Missing) + (rec.Missing.Count >= 30 ? " …（仅列前 30）" : "");
        NoteText.Text = "这些人今天有打卡，但 HR 的 timer_list 里还没有——可能是那边还没点「处理」，也可能是没排班/没匹配上卡号。";
    }

    private static string FormatDay(string day) =>
        day.Length == 8 ? $"{day[..4]}-{day.Substring(4, 2)}-{day.Substring(6, 2)}" : day;

    private void BringAgain_Click(object sender, RoutedEventArgs e)
    {
        var r = HrBridgeService.BringUpProcessWindow(_config);
        if (!r.Ok) MessageBox.Show(r.Message, "处理", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void Reconcile_Click(object sender, RoutedEventArgs e)
    {
        var rec = await HrBridgeService.ReconcileAsync(_config, DateTime.Today.ToString("yyyyMMdd"),
            CancellationToken.None);
        Render(rec);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
