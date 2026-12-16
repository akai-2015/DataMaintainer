using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>
/// 服务与网页页：一个端口两个入口——/mcp 给豆包等智能体，/ot 给文员填加班单。
/// 服务本体在 WebHostService（Kestrel，跑在主程序进程里），这页只负责开关、地址复制和状态展示。
/// </summary>
public partial class WebServiceView : UserControl
{
    private AppConfig? _config;
    private LogService? _log;
    private WebHostService? _host;
    private bool _busy;

    public WebServiceView()
    {
        InitializeComponent();
        ToolList.ItemsSource = McpTools.Describe().Select(t => new
        {
            Name = ToolName(t),
            Desc = ToolDesc(t)
        }).ToList();
    }

    /// <summary>设置页被点开时通知主窗口（主窗口才知道怎么弹设置）。</summary>
    public event Action? SettingsRequested;

    public void Attach(AppConfig config, LogService log, WebHostService host)
    {
        _config = config;
        _log = log;
        _host = host;
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_config is null || _host is null) return;
        var w = _config.Web;
        var running = _host.Running;

        var ip = WebHostService.LocalIp();
        var port = running ? _host.Port : w.Port;

        StateValue.Text = running ? "运行中" : "未启动";
        StateValue.Foreground = (Brush)FindResource(running ? "Success" : "TextMuted");
        StateDot.Fill = (Brush)FindResource(running ? "Success" : "TextMuted");
        StateHint.Text = running
            ? $"MCP {(w.McpEnabled ? "开" : "关")} · 加班单 {(w.OvertimeEnabled ? "开" : "关")}"
            : (string.IsNullOrWhiteSpace(_host.LastError) ? "设置 → 接口与网页 里可开" : "上次失败：" + _host.LastError);

        IpValue.Text = ip;
        PortHint.Text = $"端口 {port}";

        McpUrlBox.Text = $"http://{ip}:{port}/mcp";
        OtUrlBox.Text = $"http://{ip}:{port}/ot";
        var authLine = string.IsNullOrWhiteSpace(w.McpToken) ? "" : $",\"headers\":{{\"Authorization\":\"Bearer {w.McpToken}\"}}";
        JsonBox.Text = "{\n  \"mcpServers\": {\n    \"data-maintainer\": {\n" +
                       $"      \"url\": \"http://{ip}:{port}/mcp\"{authLine}\n" +
                       "    }\n  }\n}";

        ToolValue.Text = w.McpEnabled ? McpTools.Describe().Length.ToString() : "关";
        TokenHint.Text = string.IsNullOrWhiteSpace(w.McpToken) ? "口令：不校验" : "口令：已开启";
        TokenBox.Text = string.IsNullOrWhiteSpace(w.McpToken) ? "（未设置 · 不校验）" : w.McpToken;

        RefreshCalls();

        ToggleButton.Content = running ? "停止服务" : "启动服务";
        ToggleButton.Style = running ? (Style)FindResource("Ghost") : (Style)FindResource("Primary");
        FootDot.Fill = (Brush)FindResource(running ? "Success" : "TextMuted");
        StatusText.Text = running
            ? $"{DateTime.Now:HH:mm:ss}  {_host.BaseUrl}/mcp  ·  {_host.BaseUrl}/ot  ·  仅本机/局域网可访问"
            : "服务未启动；启动后上面的地址才能用";

        await RefreshOvertimeStatsAsync();
    }

    private async Task RefreshOvertimeStatsAsync()
    {
        if (_config is null) return;
        if (!_config.Web.OvertimeEnabled)
        {
            OtValue.Text = "关";
            OtHint.Text = "已关闭";
            return;
        }

        var cs = string.IsNullOrWhiteSpace(_config.Web.OvertimeConnectionString)
            ? AttendanceService.ResolveConnectionString(_config)
            : _config.Web.OvertimeConnectionString;
        if (string.IsNullOrWhiteSpace(cs))
        {
            OtValue.Text = "—";
            OtHint.Text = "没配数据库";
            OtDbText.Text = "先在「设置 → 接口与网页」里指定加班单用哪个库（默认用考勤那个 SQL Server）。";
            return;
        }

        OtDbText.Text = string.IsNullOrWhiteSpace(_config.Web.OvertimeConnectionString)
            ? "当前用考勤那个 SQL Server；表名 dm_ot_user / dm_ot_form / dm_ot_item，不动 HR 自己的表。"
            : "当前用「设置 → 接口与网页」里单独指定的库。";

        try
        {
            var admin = new OvertimeService.OtUser { Login = "ui", Role = "admin" };
            var forms = await OvertimeService.FormsAsync(cs, admin, "all", CancellationToken.None, 500);
            var month = DateTime.Today.ToString("yyyyMM");
            var cur = forms.Where(f => f.OtDate.StartsWith(month)).ToList();
            OtValue.Text = cur.Count.ToString("N0");
            var pending = forms.Count(f => f.Status == "submitted");
            OtHint.Text = pending > 0 ? $"待审核 {pending} 张" : "暂无待审";
        }
        catch (Exception ex)
        {
            OtValue.Text = "—";
            OtHint.Text = "读取失败";
            _log?.Write("[服务] 加班单统计读取失败：" + ex.Message);
        }
    }

    private async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null || _host is null || _log is null || _busy) return;
        _busy = true;
        ToggleButton.IsEnabled = false;
        try
        {
            if (_host.Running) await _host.StopAsync();
            else await _host.StartAsync(_config, _log, _config.Web.Port);
        }
        finally
        {
            _busy = false;
            ToggleButton.IsEnabled = true;
        }
        await RefreshAsync();
    }

    private void CopyMcp_Click(object sender, RoutedEventArgs e) => Copy(McpUrlBox.Text);
    private void CopyOt_Click(object sender, RoutedEventArgs e) => Copy(OtUrlBox.Text);
    private void CopyJson_Click(object sender, RoutedEventArgs e) => Copy(JsonBox.Text);
    private void CopyToken_Click(object sender, RoutedEventArgs e) => Copy(_config?.Web.McpToken ?? "");

    /// <summary>生成访问口令：写进配置 → 重启服务 → 刷新页面（JSON 会自动带上 Bearer）。</summary>
    private async void GenToken_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null || _log is null || _host is null || _busy) return;
        _busy = true;
        try
        {
            _config.Web.McpToken = WebHostService.NewToken();
            ConfigService.Save(_config);
            _log.Write("[服务] MCP 口令已更新");

            if (_host.Running)
            {
                await _host.StopAsync();
                await _host.StartAsync(_config, _log, _config.Web.Port);
            }
        }
        catch (Exception ex)
        {
            _log?.Write("[服务] 生成口令失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
        }
        await RefreshAsync();
        Copy(_config.Web.McpToken);
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  已生成新口令并复制到剪贴板";
    }

    private void RefreshCalls_Click(object sender, RoutedEventArgs e) => RefreshCalls();

    private void RefreshCalls()
    {
        if (_host is null) return;
        var calls = _host.RecentCalls(40);
        var okBrush = (Brush)FindResource("Success");
        var errBrush = (Brush)FindResource("Danger");

        CallList.ItemsSource = calls.Select(c => new
        {
            Time = c.At.ToString("HH:mm:ss"),
            Tool = c.Tool,
            Args = string.IsNullOrWhiteSpace(c.Args) ? c.Ip : $"{c.Args}   ·   {c.Ip}",
            Meta = $"{(c.Ok ? "ok" : "err")} {c.Ms}ms",
            MetaBrush = c.Ok ? okBrush : errBrush
        }).ToList();

        var total = _host.CallCount;
        CallSummary.Text = total == 0
            ? "还没有调用"
            : $"累计 {total:N0} 次 · 下面是最新 {Math.Min(total, 40)} 条（明细见 logs\\mcp-calls.jsonl）";
    }

    private void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            StatusText.Text = $"{DateTime.Now:HH:mm:ss}  已复制：{text}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private void OpenOt_Click(object sender, RoutedEventArgs e)
    {
        if (_host is null || _config is null) return;
        if (!_host.Running)
        {
            MessageBox.Show("服务还没启动。点右上角「启动服务」后再打开。", "加班单网页",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(OtUrlBox.Text) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打不开浏览器：" + ex.Message, "加班单网页", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private static string ToolName(object tool)
    {
        var p = tool.GetType().GetProperty("name");
        return p?.GetValue(tool)?.ToString() ?? "";
    }

    private static string ToolDesc(object tool)
    {
        var p = tool.GetType().GetProperty("description");
        return p?.GetValue(tool)?.ToString() ?? "";
    }
}
