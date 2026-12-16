using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using DataMaintainer.Models;

namespace DataMaintainer.Services;

public static class ConfigService
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public static string BaseDirectory => AppContext.BaseDirectory;

    public static string ConfigPath => Path.Combine(BaseDirectory, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, ReadOptions);
                if (cfg is not null)
                {
                    Normalize(cfg);
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"配置文件读取失败：{ex.Message}", ex);
        }

        var fresh = CreateDefault();
        Save(fresh);
        return fresh;
    }

    public static void Save(AppConfig config)
    {
        Normalize(config);
        var json = JsonSerializer.Serialize(config, WriteOptions);
        File.WriteAllText(ConfigPath, json);
    }

    /// <summary>深拷贝一份配置，供设置窗口编辑，取消时可整份丢弃。</summary>
    public static AppConfig Clone(AppConfig config)
    {
        var json = JsonSerializer.Serialize(config, WriteOptions);
        var copy = JsonSerializer.Deserialize<AppConfig>(json, ReadOptions) ?? new AppConfig();
        Normalize(copy);
        return copy;
    }

    /// <summary>把 source 的内容原地写进 target（保持对象引用不变，运行中的服务才能看到新配置）。</summary>
    public static void CopyInto(AppConfig source, AppConfig target)
    {
        Normalize(source);

        target.BackupRoot = source.BackupRoot;
        target.KeepBackups = source.KeepBackups;
        target.IntervalMinutes = source.IntervalMinutes;
        target.AutoStartSchedule = source.AutoStartSchedule;
        target.CommandTimeoutSeconds = source.CommandTimeoutSeconds;
        target.AuthCode = source.AuthCode;
        target.Update = source.Update;
        target.Attendance = source.Attendance;
        target.Web = source.Web;

        target.Targets.Clear();
        target.Targets.AddRange(source.Targets);
    }

    private static void Normalize(AppConfig cfg)
    {
        if (cfg.KeepBackups <= 0) cfg.KeepBackups = 5;
        if (cfg.IntervalMinutes <= 0) cfg.IntervalMinutes = 60;
        if (cfg.CommandTimeoutSeconds <= 0) cfg.CommandTimeoutSeconds = 120;
        if (string.IsNullOrWhiteSpace(cfg.BackupRoot)) cfg.BackupRoot = "Backups";
        cfg.Targets ??= new List<TargetConfig>();
        cfg.Update ??= new UpdateSettings();
        cfg.Attendance ??= new AttendanceSettings();
        cfg.Attendance.Devices ??= new List<AttDevice>();
        if (cfg.Attendance.ProbeMinutes <= 0) cfg.Attendance.ProbeMinutes = 5;
        if (cfg.Attendance.PullMinutes <= 0) cfg.Attendance.PullMinutes = 10;
        if (cfg.Attendance.ProbeTimeoutMs <= 0) cfg.Attendance.ProbeTimeoutMs = 2500;

        // 定时采集时间点：清洗 + 补足默认。老配置只有「采集间隔」没有时间点，这里补成默认 4 个再按规则洗一次。
        var times = CollectSchedule.Normalize(cfg.Attendance.CollectTimes);
        if (times.Count == 0) times = CollectSchedule.Normalize(CollectSchedule.Default);
        while (times.Count < CollectSchedule.MinPoints)
        {
            // 少了就往默认值里找还能放进去的（保持间隔 ≥ 60 分钟），实在放不下就整组用默认
            var added = false;
            foreach (var d in CollectSchedule.Default)
            {
                var candidate = CollectSchedule.Normalize(times.Append(d));
                if (candidate.Count > times.Count && CollectSchedule.Validate(candidate).Ok)
                {
                    times = candidate;
                    added = true;
                    break;
                }
            }
            if (!added) { times = CollectSchedule.Normalize(CollectSchedule.Default); break; }
        }
        // 手改配置把间隔改乱了也不让规则破掉，直接回默认
        if (!CollectSchedule.Validate(times).Ok) times = CollectSchedule.Normalize(CollectSchedule.Default);
        cfg.Attendance.CollectTimes = times;

        foreach (var t in cfg.Targets)
        {
            t.Tasks ??= new List<MaintenanceTask>();
            if (string.IsNullOrWhiteSpace(t.Type)) t.Type = "SqlServer";
        }
    }

    /// <summary>第一次运行时的示例配置，按自己的库改一改就能用。</summary>
    private static AppConfig CreateDefault()
    {
        return new AppConfig
        {
            KeepBackups = 5,
            IntervalMinutes = 60,
            Targets =
            {
                new TargetConfig
                {
                    Name = "业务库（SQL Server）",
                    Type = "SqlServer",
                    ConnectionString = "Server=127.0.0.1;Database=YourDb;User Id=sa;Password=yourPassword;TrustServerCertificate=True;Encrypt=False",
                    Tasks =
                    {
                        new MaintenanceTask
                        {
                            Enabled = false,
                            Name = "示例：更新状态字段",
                            Kind = "Update",
                            Sql = "UPDATE dbo.Order SET Status = 2 WHERE Status = 1 AND CreateTime < '{YESTERDAY}'",
                            PreviewSql = "SELECT COUNT(*) FROM dbo.Order WHERE Status = 1 AND CreateTime < '{YESTERDAY}'"
                        },
                        new MaintenanceTask
                        {
                            Enabled = false,
                            Name = "示例：清理历史日志",
                            Kind = "Delete",
                            Sql = "DELETE FROM dbo.SyncLog WHERE LogTime < '{TODAY}'",
                            PreviewSql = "SELECT COUNT(*) FROM dbo.SyncLog WHERE LogTime < '{TODAY}'"
                        }
                    }
                },
                new TargetConfig
                {
                    Name = "本地台账（Access）",
                    Type = "Access",
                    MdbPath = @"D:\Data\ledger.mdb",
                    Tasks =
                    {
                        new MaintenanceTask
                        {
                            Enabled = false,
                            Name = "示例：更新导出标记",
                            Kind = "Update",
                            Sql = "UPDATE Ledger SET Exported = True WHERE ExportDate < '{YESTERDAY}'",
                            PreviewSql = "SELECT COUNT(*) FROM Ledger WHERE ExportDate < '{YESTERDAY}'"
                        }
                    }
                }
            }
        };
    }
}
