using System.IO;
using DataMaintainer.Models;

namespace DataMaintainer.Services;

/// <summary>一次完整流程：备份 → 清理旧备份 → 事务内执行预设语句。</summary>
public sealed class RunnerService
{
    private const string AuthPlaceholder = "{AUTH_CODE}";

    private readonly AppConfig _config;
    private readonly LogService _log;

    public RunnerService(AppConfig config, LogService log)
    {
        _config = config;
        _log = log;
    }

    public bool IsRunning { get; private set; }

    /// <summary>把隐藏的语句按界面输入的参数展开；缺少必需参数的项目会被跳过。</summary>
    private List<MaintenanceTask> Materialize(TargetConfig target, IEnumerable<MaintenanceTask> source)
    {
        // 每个库可以有自己的授权码；没单独填就用全局默认值。
        var authCode = string.IsNullOrWhiteSpace(target.AuthCode) ? _config.AuthCode : target.AuthCode;

        var list = new List<MaintenanceTask>();
        foreach (var task in source.Where(t => t.Enabled && !string.IsNullOrWhiteSpace(t.Sql)))
        {
            var sql = task.Sql;
            if (sql.Contains(AuthPlaceholder, StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(authCode))
                {
                    _log.Write($"[{target.Name}] 跳过“{task.Name}”：还没有填写新的授权码。");
                    continue;
                }

                sql = sql.Replace(AuthPlaceholder, authCode.Trim());
            }

            list.Add(new MaintenanceTask
            {
                Enabled = true,
                Name = task.Name,
                Description = task.Description,
                Action = task.Action,
                Kind = task.Kind,
                Sql = sql,
                PreviewSql = task.PreviewSql
            });
        }

        return list;
    }

    /// <summary>取某个目标下属于某个按钮（Delete / Replace）的启用项目。</summary>
    public static List<MaintenanceTask> Pick(TargetConfig target, string action) =>
        target.Tasks.Where(t => t.Enabled && string.Equals(t.Action, action, StringComparison.OrdinalIgnoreCase)).ToList();

    public Task<bool> RunAsync(TargetConfig target, CancellationToken ct) =>
        RunAsync(target, target.Tasks, ct);

    public async Task<bool> RunAsync(TargetConfig target, IEnumerable<MaintenanceTask> source, CancellationToken ct)
    {
        if (IsRunning)
        {
            _log.Write("已有任务在运行，本次跳过。");
            return false;
        }

        IsRunning = true;
        try
        {
            var tasks = Materialize(target, source);

            if (tasks.Count == 0)
            {
                _log.Write($"[{target.Name}] 没有可执行的项目，跳过。");
                return true;
            }

            _log.Write($"[{target.Name}] ===== 开始：{tasks.Count} 个项目 =====");

            if (!target.SkipBackup)
            {
                try
                {
                    string dir;
                    if (!target.IsAccess && string.IsNullOrWhiteSpace(target.BackupDirectory))
                    {
                        dir = await BackupService.ResolveSqlServerDirectoryAsync(target, ct);
                        _log.Write($"「备份到」没填，改用服务器默认备份目录 → {dir}");
                    }
                    else
                    {
                        dir = BackupService.ResolveDirectory(_config, target);
                        _log.Write($"备份中 → {dir}");

                        // SQL Server 是服务器自己在写文件：填了本机路径会报 3201，先问一下服务器能不能看到
                        if (!target.IsAccess && !await BackupService.SqlServerCanSeeDirectoryAsync(target, dir, ct))
                        {
                            var fallback = await BackupService.ResolveSqlServerDirectoryAsync(target, ct);
                            _log.Write($"服务器看不到这个目录（填的是本机路径），改用服务器默认备份目录 → {fallback}");
                            dir = fallback;
                        }
                    }

                    if (target.IsAccess)
                    {
                        // 备份前把可能占用的连接释放掉（本程序不常驻连接，这里只是兜底）
                        var file = BackupService.BackupAccess(target, dir);
                        _log.Write($"备份完成：{Path.GetFileName(file)}（{new FileInfo(file).Length / 1024} KB）");
                        BackupService.ApplyRetention(dir, "*" + Path.GetExtension(target.MdbPath), _config.KeepBackups, _log.Write);
                    }
                    else
                    {
                        await BackupService.BackupSqlServerAsync(target, dir, _config.CommandTimeoutSeconds, _log.Write, ct);
                        await BackupService.ApplySqlRetentionAsync(target, dir, _config.KeepBackups, _log.Write, ct);
                    }
                }
                catch (Exception ex)
                {
                    _log.Write("备份失败，本次修改已中止：" + ex.Message);
                    return false;
                }
            }
            else
            {
                _log.Write("已配置跳过备份，直接执行（风险自负）。");
            }

            await DatabaseService.ExecuteTasksAsync(target, tasks, _config.CommandTimeoutSeconds, _log.Write, ct);
            _log.Write($"[{target.Name}] ===== 完成 =====");
            return true;
        }
        catch (OperationCanceledException)
        {
            _log.Write($"[{target.Name}] 已取消。");
            return false;
        }
        catch (Exception ex)
        {
            _log.Write($"[{target.Name}] 失败：{ex.Message}");
            return false;
        }
        finally
        {
            IsRunning = false;
        }
    }

    /// <summary>只做备份，不执行任何修改。</summary>
    public async Task BackupOnlyAsync(TargetConfig target, CancellationToken ct)
    {
        _log.Write($"[{target.Name}] 手动备份开始");
        try
        {
            string dir;
            if (!target.IsAccess && string.IsNullOrWhiteSpace(target.BackupDirectory))
            {
                dir = await BackupService.ResolveSqlServerDirectoryAsync(target, ct);
                _log.Write($"「备份到」没填，改用服务器默认备份目录 → {dir}");
            }
            else
            {
                dir = BackupService.ResolveDirectory(_config, target);
                _log.Write($"备份中 → {dir}");

                if (!target.IsAccess && !await BackupService.SqlServerCanSeeDirectoryAsync(target, dir, ct))
                {
                    var fallback = await BackupService.ResolveSqlServerDirectoryAsync(target, ct);
                    _log.Write($"服务器看不到这个目录（填的是本机路径），改用服务器默认备份目录 → {fallback}");
                    dir = fallback;
                }
            }

            if (target.IsAccess)
            {
                var file = BackupService.BackupAccess(target, dir);
                _log.Write($"备份完成：{Path.GetFileName(file)}（{new FileInfo(file).Length / 1024} KB）");
                BackupService.ApplyRetention(dir, "*" + Path.GetExtension(target.MdbPath), _config.KeepBackups, _log.Write);
            }
            else
            {
                await BackupService.BackupSqlServerAsync(target, dir, _config.CommandTimeoutSeconds, _log.Write, ct);
                await BackupService.ApplySqlRetentionAsync(target, dir, _config.KeepBackups, _log.Write, ct);
            }
        }
        catch (Exception ex)
        {
            _log.Write($"备份失败：{ex.Message}");
        }
    }

    /// <summary>定时运行时依次处理所有目标：先删除、再替换，整批只备份一次。</summary>
    public async Task RunAllAsync(CancellationToken ct)
    {
        foreach (var target in _config.Targets)
        {
            if (ct.IsCancellationRequested) break;

            var batch = target.Tasks
                .Where(t => t.Enabled &&
                            (string.Equals(t.Action, "Delete", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(t.Action, "Replace", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (batch.Count == 0) continue;
            await RunAsync(target, batch, ct);
        }
    }
}
