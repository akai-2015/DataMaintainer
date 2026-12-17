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
        var tokens = w.ActiveTokens();
        var first = tokens.Count > 0 ? tokens[0] : "";
        JsonBox.Text = BuildJson(ip, port, first);

        ToolValue.Text = w.McpEnabled ? McpTools.Describe().Length.ToString() : "关";
        TokenHint.Text = tokens.Count == 0 ? "令牌：不校验" : $"令牌：{tokens.Count} 个";
        RefreshTokenList();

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
            ? "当前用考勤那个 SQL Server；表名 dm_ot（一人一行）/ dm_ot_type / dm_ot_user，不动 HR 自己的表。"
            : "当前用「设置 → 接口与网页」里单独指定的库。";

        try
        {
            var admin = new OvertimeService.OtUser { Login = "ui", Role = "admin" };
            var rows = await OvertimeService.RowsAsync(cs, admin, "all", null, null, null, null,
                CancellationToken.None, 5000);
            var month = DateTime.Today.ToString("yyyyMM");
            var cur = rows.Where(r => r.OtDate.StartsWith(month)).ToList();
            OtValue.Text = cur.Count.ToString("N0");
            var pending = rows.Count(r => r.Status == "submitted");
            OtHint.Text = pending > 0 ? $"待审核 {pending} 条" : "暂无待审";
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

    /// <summary>复制整段 MCP 配置 JSON（按当前实际在跑的地址与第一把令牌临时拼，避免复制到旧端口）。</summary>
    private void CopyJson_Click(object sender, RoutedEventArgs e)
    {
        string json;
        try
        {
            CurrentIpPort(out var ip, out var port);
            var tokens = _config?.Web.ActiveTokens();
            json = BuildJson(ip, port, tokens is { Count: > 0 } ? tokens[0] : "");
            JsonBox.Text = json;
        }
        catch
        {
            json = JsonBox.Text;
        }

        Copy(json);
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  已复制整段 MCP 配置，粘到豆包的 MCP 设置（HTTP / 远程）里即可";
    }

    /// <summary>生成一份能直接贴进豆包 / Cherry Studio 的 MCP 配置（带这把令牌）。</summary>
    private static string BuildJson(string ip, int port, string token)
    {
        var s = "{\n  \"mcpServers\": {\n    \"data-maintainer\": {\n" +
                "      \"type\": \"http\",\n" +
                "      \"url\": \"http://" + ip + ":" + port + "/mcp\"";
        if (!string.IsNullOrWhiteSpace(token))
            s += ",\n      \"headers\": { \"Authorization\": \"Bearer " + token + "\" }";
        return s + "\n    }\n  }\n}";
    }

    private string CurrentIpPort(out string ip, out int port)
    {
        ip = WebHostService.LocalIp();
        port = _host?.Running == true ? _host.Port : (_config?.Web.Port ?? 18083);
        return ip;
    }

    /// <summary>复制某一行的 MCP 配置（用这一行的令牌，不是第一把）。</summary>
    private void CopyRowJson_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not { } row) return;
        var token = row.GetType().GetProperty("Token")?.GetValue(row)?.ToString() ?? "";
        CurrentIpPort(out var ip, out var port);
        Copy(BuildJson(ip, port, token));
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  已复制这份 MCP 配置（含该令牌），粘到豆包的 MCP 设置里即可";
    }

    /// <summary>加班单网页用的库连接串（留空 = 用考勤那个 SQL Server）。</summary>
    private string? OtCs()
    {
        if (_config is null) return null;
        return string.IsNullOrWhiteSpace(_config.Web.OvertimeConnectionString)
            ? AttendanceService.ResolveConnectionString(_config)
            : _config.Web.OvertimeConnectionString;
    }

    private void SetOtPwdHint(string text, bool ok)
    {
        OtPwdHint.Text = text;
        OtPwdHint.Foreground = (Brush)FindResource(ok ? "Success" : "Danger");
    }

    /// <summary>服务器端改某个网页账号的密码：不用旧密码，也不用登录网页。</summary>
    private async void SaveOtPwd_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        var cs = OtCs();
        if (string.IsNullOrWhiteSpace(cs))
        {
            SetOtPwdHint("没配数据库：先在 设置 → 接口与网页 里指定加班单用哪个库。", false);
            return;
        }

        var login = (OtPwdLogin.Text ?? "").Trim();
        var pwd = OtPwdNew.Password;
        if (pwd.Length < 6)
        {
            SetOtPwdHint("新密码至少 6 位。", false);
            OtPwdNew.Focus();
            return;
        }

        try
        {
            var err = await OvertimeService.SetPasswordAsync(cs, login, pwd, CancellationToken.None);
            if (err != "")
            {
                SetOtPwdHint(err, false);
                return;
            }
            OtPwdNew.Clear();
            SetOtPwdHint($"已保存：{login} 的密码已更新，网页立刻生效（旧密码作废）。", true);
            _log?.Write("[服务] 网页账号密码已修改：" + login);
        }
        catch (Exception ex)
        {
            SetOtPwdHint("保存失败：" + ex.Message, false);
            _log?.Write("[服务] 网页账号改密码失败：" + ex.Message);
        }
    }

    /// <summary>把 admin 重置成 admin123 并恢复启用（账号被删也能建回来）。</summary>
    private async void ResetOtPwd_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        var cs = OtCs();
        if (string.IsNullOrWhiteSpace(cs))
        {
            SetOtPwdHint("没配数据库：先在 设置 → 接口与网页 里指定加班单用哪个库。", false);
            return;
        }

        var ok = MessageBox.Show("把网页管理员 admin 的密码重置成 admin123（并重新启用）？", "重置管理员密码",
            MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;

        try
        {
            var err = await OvertimeService.ResetAdminAsync(cs, CancellationToken.None);
            if (err != "")
            {
                SetOtPwdHint(err, false);
                return;
            }
            OtPwdLogin.Text = "admin";
            OtPwdNew.Clear();
            SetOtPwdHint("已重置：admin / admin123，网页立刻可用（登录后建议马上改成自己的）。", true);
            _log?.Write("[服务] 网页管理员密码已重置为默认");
        }
        catch (Exception ex)
        {
            SetOtPwdHint("重置失败：" + ex.Message, false);
            _log?.Write("[服务] 重置管理员密码失败：" + ex.Message);
        }
    }

    /// <summary>令牌列表：名称 / 脱敏令牌 / 创建时间，每行带复制、重置、删除。</summary>
    private void RefreshTokenList()
    {
        if (_config is null) return;

        // 老配置里只有一个令牌（McpToken）：第一次打开这页时搬进清单，免得两套并存
        if (_config.Web.McpTokens.Count == 0 && !string.IsNullOrWhiteSpace(_config.Web.McpToken))
        {
            _config.Web.McpTokens.Add(new DataMaintainer.Models.McpTokenEntry
            {
                Name = "默认令牌（旧）",
                Token = _config.Web.McpToken.Trim(),
                Created = "迁移于 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            });
            _config.Web.McpToken = "";
            try { ConfigService.Save(_config); }
            catch (Exception ex) { _log?.Write("[服务] 迁移旧令牌失败：" + ex.Message); }
        }

        var list = _config.Web.McpTokens.Select(t => new
        {
            t.Name,
            t.Token,
            t.Created,
            Mask = WebHostService.MaskToken(t.Token)
        }).ToList();

        TokenList.ItemsSource = null;
        TokenList.ItemsSource = list;
        TokenEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TokenCountText.Text = list.Count == 0 ? "" : $"共 {list.Count} 个";
        TokenState.Text = list.Count == 0
            ? "不校验 · 任何客户端都能调（只建议本机这样用）"
            : "已开启 · 请求头必须带 Authorization: Bearer <令牌>";
        TokenState.Foreground = (Brush)FindResource(list.Count == 0 ? "TextMuted" : "Success");
    }

    /// <summary>复制某一行令牌的全文。</summary>
    private void CopyRowToken_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not { } row) return;
        var token = row.GetType().GetProperty("Token")?.GetValue(row)?.ToString() ?? "";
        if (token.Length == 0) return;
        Copy(token);
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  已复制令牌（{token.Length} 位）到剪贴板";
    }

    /// <summary>重置某一行：换一个新令牌，旧的立刻失效。</summary>
    private async void ResetRowToken_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null || _host is null || _log is null) return;
        if (_busy)
        {
            StatusText.Text = $"{DateTime.Now:HH:mm:ss}  上一个改动还在生效中，稍等一下再点";
            return;
        }
        if ((sender as FrameworkElement)?.DataContext is not { } row) return;
        var token = row.GetType().GetProperty("Token")?.GetValue(row)?.ToString() ?? "";
        var entry = _config.Web.McpTokens.FirstOrDefault(t => t.Token == token);
        if (entry is null) return;

        entry.Token = WebHostService.NewToken();
        entry.Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        await SaveAndRestartAsync($"「{entry.Name}」的令牌已换新，旧的立即失效");
        Copy(entry.Token);
    }

    /// <summary>删除某一行的令牌。</summary>
    private async void DelRowToken_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null || _host is null || _log is null) return;
        if (_busy)
        {
            StatusText.Text = $"{DateTime.Now:HH:mm:ss}  上一个改动还在生效中，稍等一下再点";
            return;
        }
        if ((sender as FrameworkElement)?.DataContext is not { } row) return;
        var token = row.GetType().GetProperty("Token")?.GetValue(row)?.ToString() ?? "";
        var entry = _config.Web.McpTokens.FirstOrDefault(t => t.Token == token);
        if (entry is null) return;

        _config.Web.McpTokens.Remove(entry);
        await SaveAndRestartAsync($"已删除令牌「{entry.Name}」");
    }

    /// <summary>保存配置并重启服务，让令牌改动立即生效。</summary>
    private async Task SaveAndRestartAsync(string message)
    {
        if (_config is null || _host is null || _log is null) return;
        _busy = true;
        try
        {
            ConfigService.Save(_config);
            _log.Write("[服务] " + message);
            if (_host.Running)
            {
                await _host.StopAsync();
                await _host.StartAsync(_config, _log, _config.Web.Port);
            }
        }
        catch (Exception ex)
        {
            _log.Write("[服务] 令牌改动失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
        }
        await RefreshAsync();
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {message}";
    }

    /// <summary>新建一个令牌：写配置 → 重启服务 → 复制到剪贴板。</summary>
    private async void GenToken_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null || _log is null || _host is null) return;
        if (_busy)
        {
            // 上一把令牌还在写盘/重启服务（1~2 秒），给个明确回执，别做成"点了没反应"
            StatusText.Text = $"{DateTime.Now:HH:mm:ss}  上一把还在生效中，稍等一下再点";
            return;
        }

        var name = string.IsNullOrWhiteSpace(NewTokenNameBox.Text)
            ? $"令牌 {_config.Web.McpTokens.Count + 1}"
            : NewTokenNameBox.Text.Trim();

        var entry = new DataMaintainer.Models.McpTokenEntry
        {
            Name = name,
            Token = WebHostService.NewToken(),
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
        };
        _config.Web.McpTokens.Add(entry);
        // 新方案只走清单；旧单令牌字段清掉，避免两份同时生效搞混
        _config.Web.McpToken = "";
        NewTokenNameBox.Text = "";

        await SaveAndRestartAsync($"已新建令牌「{name}」");
        Copy(entry.Token);
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  已新建令牌「{name}」并复制到剪贴板";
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

    /// <summary>人员信息网页（/emp）：跟加班单同一个端口、同一套账号。</summary>
    private void OpenEmp_Click(object sender, RoutedEventArgs e)
    {
        if (_host is null || _config is null) return;
        if (!_host.Running)
        {
            MessageBox.Show("服务还没启动。点右上角「启动服务」后再打开。", "人员信息网页",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var port = _config.Web.Port > 0 ? _config.Web.Port : 18083;
            Process.Start(new ProcessStartInfo($"http://{WebHostService.LocalIp()}:{port}/emp") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打不开浏览器：" + ex.Message, "人员信息网页", MessageBoxButton.OK, MessageBoxImage.Warning);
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
