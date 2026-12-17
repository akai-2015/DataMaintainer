using System.Windows;
using System.Windows.Controls;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>
/// 节假日维护：哪些天是国假（整天 3 倍）、哪些周末是补班（按平日算）。
/// 数据在本工具自己的表 dm_holiday，不动 HR 的 timer_holiday（那张表是空的，也没有补班标记）。
/// </summary>
public partial class HolidayWindow : Window
{
    private readonly AppConfig _config;
    private readonly LogService? _log;
    private List<WageService.Holiday> _rows = new();

    public HolidayWindow(AppConfig config, LogService? log)
    {
        InitializeComponent();
        _config = config;
        _log = log;
        DayPicker.SelectedDate = DateTime.Today;
        Loaded += async (_, _) => await LoadAsync();
    }

    /// <summary>有改动（日账要重算正班/加班）。</summary>
    public bool Changed { get; private set; }

    private string Cs => AttendanceService.ResolveConnectionString(_config);

    private async Task LoadAsync()
    {
        try
        {
            _rows = await WageService.AllAsync(Cs, CancellationToken.None);
            HolidayGrid.ItemsSource = _rows;
            CountText.Text = $"{_rows.Count} 天" +
                             (_rows.Count == 0 ? "（还没填：国假这几天只能按周六周日 2 倍算）" : "");
        }
        catch (Exception ex)
        {
            PushStatus("读节假日失败：" + ex.Message);
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (DayPicker.SelectedDate is not { } d)
        {
            PushStatus("先选日期");
            return;
        }
        var kind = (KindCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "H";
        try
        {
            SaveButton.IsEnabled = false;
            var err = await WageService.SaveAsync(Cs, d.ToString("yyyyMMdd"), NameBox.Text.Trim(), kind,
                CancellationToken.None);
            if (err != "")
            {
                PushStatus(err);
                return;
            }
            Changed = true;
            await LoadAsync();
            PushStatus($"已保存 {d:yyyy-MM-dd}（{(kind == "W" ? "调休上班" : "国假 3 倍")}）");
            _log?.Write($"[节假日] 保存 {d:yyyyMMdd} {NameBox.Text.Trim()} kind={kind}");
        }
        catch (Exception ex)
        {
            PushStatus("保存失败：" + ex.Message);
        }
        finally
        {
            SaveButton.IsEnabled = true;
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (HolidayGrid.SelectedItem is not WageService.Holiday h)
        {
            PushStatus("先在下面选一天");
            return;
        }
        try
        {
            await WageService.DeleteAsync(Cs, h.Day, CancellationToken.None);
            Changed = true;
            await LoadAsync();
            PushStatus($"已删除 {h.DayText}");
        }
        catch (Exception ex)
        {
            PushStatus("删除失败：" + ex.Message);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void PushStatus(string text) => StatusText.Text = $"{DateTime.Now:HH:mm:ss} {text}";
}
