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

    public List<TargetConfig> Targets { get; set; } = new();
}

/// <summary>考勤与采集：5 台中控考勤机的探活与打卡读取。</summary>
public sealed class AttendanceSettings
{
    /// <summary>设备探活间隔（分钟）。</summary>
    public int ProbeMinutes { get; set; } = 5;

    /// <summary>打卡同步/采集间隔（分钟）。</summary>
    public int PullMinutes { get; set; } = 10;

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

    /// <summary>自动处理时往前覆盖的天数（含当天）。</summary>
    public int ProcessDays { get; set; } = 7;

    /// <summary>打卡正本所在的库（留空就用第一个填了连接串的 SQL Server 目标）。</summary>
    public string ConnectionString { get; set; } = "";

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
