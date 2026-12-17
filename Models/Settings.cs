using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DataMaintainer.Models;

/// <summary>整个工具的配置，保存在 exe 同目录的 config.json。</summary>
public sealed class AppConfig
{
    /// <summary>备份根目录；相对路径按 exe 所在目录解析。</summary>
    public string BackupRoot { get; set; } = "Backups";

    /// <summary>每个目标保留的备份份数，超出后自动删除最旧的。</summary>
    public int KeepBackups { get; set; } = 5;

    /// <summary>定时执行间隔（分钟）。</summary>
    public int IntervalMinutes { get; set; } = 60;

    /// <summary>程序启动后立即开始定时。</summary>
    public bool AutoStartSchedule { get; set; }

    /// <summary>SQL 命令超时（秒）。</summary>
    public int CommandTimeoutSeconds { get; set; } = 120;

    /// <summary>默认授权码：目标里没单独填时用它（写入 app_para.para_id = soft_ver_auth）。</summary>
    public string AuthCode { get; set; } = "";

    /// <summary>在线升级设置。</summary>
    public UpdateSettings Update { get; set; } = new();

    /// <summary>考勤机采集设置（左侧菜单「考勤与采集」用）。</summary>
    public AttendanceSettings Attendance { get; set; } = new();

    /// <summary>对外服务：MCP 接口 + 加班单网页。</summary>
    public WebSettings Web { get; set; } = new();

    public List<TargetConfig> Targets { get; set; } = new();
}

/// <summary>
/// 对外服务（本机 HTTP）：一路 MCP（给豆包等智能体用），一路加班单网页（给各部门文员用）。
/// 同一个端口，MCP 在 /mcp，网页在 /ot。
/// </summary>
public sealed class WebSettings
{
    /// <summary>启动时一起启动（关掉就只跑桌面功能）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>监听端口（局域网内其他电脑用 http://本机IP:端口 访问）。固定用这一个，地址不会漂。</summary>
    public int Port { get; set; } = 18083;

    /// <summary>端口被别的程序占用时不要自动往后顺延（地址保持稳定，宁可报错让人去处理占用）。</summary>
    public bool PortFixed { get; set; } = true;

    /// <summary>MCP 接口开关。</summary>
    public bool McpEnabled { get; set; } = true;

    /// <summary>MCP 访问令牌（旧字段，单个）；新建的多令牌都在 McpTokens 里。留空表示不校验。</summary>
    public string McpToken { get; set; } = "";

    /// <summary>MCP 访问令牌清单：可以给不同客户端各发一个，删掉某个不影响其它。</summary>
    public List<McpTokenEntry> McpTokens { get; set; } = new();

    /// <summary>把旧字段和新清单合成一份有效令牌列表（去空去重）。</summary>
    public List<string> ActiveTokens()
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(McpToken)) list.Add(McpToken.Trim());
        foreach (var t in McpTokens)
        {
            var v = t.Token?.Trim() ?? "";
            if (v.Length > 0 && !list.Contains(v)) list.Add(v);
        }
        return list;
    }

    /// <summary>加班单网页开关。</summary>
    public bool OvertimeEnabled { get; set; } = true;

    /// <summary>提交后满几天没审核，第几天中午 12:00 自动通过（3 = 提交当天算第 1 天）。0 表示不自动通过。</summary>
    public int AutoApproveDay { get; set; } = 3;

    /// <summary>自动通过时在审批意见里留的说明（可改）。</summary>
    public string AutoApproveNote { get; set; } = "提交满 3 天未审核，系统自动通过";

    /// <summary>待审核重复提醒：从提交到今天，每天这几个点提醒一次（HH:mm）。</summary>
    public List<string> RemindTimes { get; set; } = new() { "09:00", "12:00", "17:00" };

    /// <summary>加班单网页所在库（留空就用考勤库）。</summary>
    public string OvertimeConnectionString { get; set; } = "";
}

/// <summary>一条 MCP 访问令牌：给哪个客户端用、什么时候建的。</summary>
public sealed class McpTokenEntry
{
    /// <summary>给谁用的（豆包 / Cherry Studio / 张三的电脑…），只是方便认。</summary>
    public string Name { get; set; } = "";

    public string Token { get; set; } = "";

    /// <summary>创建时间 yyyy-MM-dd HH:mm。</summary>
    public string Created { get; set; } = "";
}

/// <summary>考勤与采集：5 台中控考勤机的探活与打卡读取。</summary>
public sealed class AttendanceSettings
{
    /// <summary>设备探活间隔（分钟）。</summary>
    public int ProbeMinutes { get; set; } = 5;

    /// <summary>旧版「采集间隔（分钟）」，已由 CollectTimes 时间点取代，只为兼容老配置保留。</summary>
    public int PullMinutes { get; set; } = 10;

    /// <summary>
    /// 定时采集的时间点（HH:mm，一天里的几个固定时刻）。规则：至少 4 个、相邻间隔 ≥ 60 分钟。
    /// 空表示没配过，读取配置时会补成默认值。
    /// </summary>
    public List<string> CollectTimes { get; set; } = new() { "08:20", "12:10", "17:40", "21:40" };

    /// <summary>探活超时（毫秒）。</summary>
    public int ProbeTimeoutMs { get; set; } = 2500;

    /// <summary>进入页面后自动开始定时探活。</summary>
    public bool AutoRefresh { get; set; }

    /// <summary>标准上班时间（HH:mm），用于日汇总判定迟到。</summary>
    public string ShiftStart { get; set; } = "08:00";

    /// <summary>标准下班时间（HH:mm），用于日汇总判定早退与工时。</summary>
    public string ShiftEnd { get; set; } = "17:30";

    /// <summary>迟到/早退宽容分钟数，卡在该范围内算正常。</summary>
    public int GraceMinutes { get; set; } = 5;

    /// <summary>采集完成后自动处理打卡数据（生成考勤汇总）。</summary>
    public bool AutoProcess { get; set; } = true;

    /// <summary>
    /// 自动把当天的打卡折成 HR 日账（timer_list）。HR 客户端那边的「打卡记录日常处理」停了以后，
    /// 日账会一整天都是空的，所以这里按时间点自己重算。
    /// </summary>
    public bool AutoLedger { get; set; } = true;

    /// <summary>自动处理日账的时间点（HH:mm）。写今天的，跨零点那一跑顺带收昨天的。</summary>
    public List<string> LedgerTimes { get; set; } = new() { "12:10", "17:45", "21:50", "00:20" };

    /// <summary>自动处理时，在职但当天没打卡的人也补一行缺勤（跟 HR 处理出来的人数对齐）。</summary>
    public bool LedgerAbsentRows { get; set; } = true;

    /// <summary>自动处理时往前覆盖的天数（含当天）。</summary>
    public int ProcessDays { get; set; } = 7;

    /// <summary>采集成功后弹窗，逐台显示每台考勤机今天采到多少条。</summary>
    public bool ShowCollectPopup { get; set; } = true;

    /// <summary>定时采集也弹窗（关了就只有手动采集弹）。</summary>
    public bool PopupOnScheduledToo { get; set; } = true;

    /// <summary>打卡正本所在的库（留空就用第一个填了连接串的 SQL Server 目标）。</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// 设备直采脚本（中控机 → 打卡正本）：配了以后「采集」会先跑它，跑完再统计；
    /// 留空就只核对库里已有的数据，不去设备上拉。
    /// </summary>
    public string SyncScript { get; set; } = "";

    /// <summary>跑直采脚本用的 node（留空按 PATH 里的 node）。</summary>
    public string SyncNode { get; set; } = "node";

    /// <summary>直采脚本一次最多跑多久（秒），超时就杀掉。</summary>
    public int SyncTimeoutSeconds { get; set; } = 300;

    /// <summary>HR 客户端启动器（oclient.exe）；「处理」按钮用它把 HR 叫起来。</summary>
    public string HrLauncher { get; set; } = @"C:\Users\Administrator\Desktop\hrm_setup\oclient.exe";

    /// <summary>HR 客户端进程名。</summary>
    public string HrProcessName { get; set; } = "client.ex";

    /// <summary>「打卡记录日常处理」窗口的类名（Delphi 窗体类）。</summary>
    public string HrFormClass { get; set; } = "TForm_Timer_Original_Rec_Process";

    /// <summary>「打卡记录日常处理」窗口标题。</summary>
    public string HrFormTitle { get; set; } = "打卡记录日常处理";

    public List<AttDevice> Devices { get; set; } = new()
    {
        new() { Ip = "192.168.50.93", Name = "生产一科", SourceId = "1", Location = "生产一科车间" },
        new() { Ip = "192.168.50.111", Name = "前台考勤机", SourceId = "2", Location = "一楼前台" },
        new() { Ip = "192.168.50.26", Name = "车间3楼", SourceId = "3", Location = "车间三楼" },
        new() { Ip = "192.168.50.87", Name = "电子车间", SourceId = "4", Location = "电子车间" },
        new() { Ip = "192.168.50.68", Name = "汽车零部件", SourceId = "5", Location = "汽车零部件车间" }
    };
}

/// <summary>一台中控考勤机。</summary>
public sealed class AttDevice
{
    public string Ip { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>对应 timer_original_rec.source_id。</summary>
    public string SourceId { get; set; } = "";
    public int Port { get; set; } = 4370;
    public string Location { get; set; } = "";
}

/// <summary>在线升级（GitHub Releases 或自定义 update.json 清单）。</summary>
public sealed class UpdateSettings
{
    /// <summary>内置升级源：程序固定读这个 GitHub 仓库的 Latest Release，界面上不用填。</summary>
    public const string DefaultRepository = "akai-2015/DataMaintainer";

    /// <summary>GitHub 仓库，格式 owner/repo；留空就用内置的 DefaultRepository。</summary>
    public string Repository { get; set; } = DefaultRepository;

    /// <summary>私有库需要的 GitHub Token（公开库留空即可）。</summary>
    public string Token { get; set; } = "";

    /// <summary>自定义清单地址（update.json）；填了就优先于 GitHub。</summary>
    public string ManifestUrl { get; set; } = "";

    /// <summary>启动时自动检查更新。</summary>
    public bool CheckOnStartup { get; set; } = true;
}

/// <summary>一个数据库目标：SQL Server 或 Access（mdb/accdb）。</summary>
public sealed class TargetConfig
{
    public string Name { get; set; } = "新目标";

    /// <summary>SqlServer 或 Access。</summary>
    public string Type { get; set; } = "SqlServer";

    /// <summary>SQL Server 连接字符串。</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>Access 数据库文件路径。</summary>
    public string MdbPath { get; set; } = "";

    /// <summary>Access 数据库密码（没有留空）。</summary>
    public string MdbPassword { get; set; } = "";

    /// <summary>单独指定备份目录；留空则用 备份根目录\目标名。</summary>
    public string BackupDirectory { get; set; } = "";

    /// <summary>这个库自己的新授权码；留空则用全局默认值 AuthCode。</summary>
    public string AuthCode { get; set; } = "";

    /// <summary>跳过备份（不建议）。</summary>
    public bool SkipBackup { get; set; }

    public List<MaintenanceTask> Tasks { get; set; } = new();

    public bool IsAccess => string.Equals(Type, "Access", StringComparison.OrdinalIgnoreCase);
}

/// <summary>一条预设动作：一段在运行前就已写好的 SQL。</summary>
public sealed class MaintenanceTask : INotifyPropertyChanged
{
    private bool _enabled = true;
    private string _name = "新任务";
    private string _description = "";
    private string _kind = "Update";
    private string _sql = "";
    private string _previewSql = "";

    public bool Enabled
    {
        get => _enabled;
        set => Set(ref _enabled, value);
    }

    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }

    /// <summary>界面上显示的一句话说明（不含 SQL）。</summary>
    public string Description
    {
        get => _description;
        set => Set(ref _description, value);
    }

    /// <summary>Update / Delete / Insert / Other，仅用于界面分类。</summary>
    public string Kind
    {
        get => _kind;
        set => Set(ref _kind, value);
    }

    /// <summary>归属的界面按钮：Delete（删除）/ Replace（替换）/ Other。</summary>
    public string Action { get; set; } = "Other";

    /// <summary>真正执行的语句，支持 {TODAY} 等占位符。</summary>
    public string Sql
    {
        get => _sql;
        set => Set(ref _sql, value);
    }

    /// <summary>可选：执行前统计预计影响行数，需返回单个数字。</summary>
    public string PreviewSql
    {
        get => _previewSql;
        set => Set(ref _previewSql, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
