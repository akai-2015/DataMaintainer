using System.Data.Common;
using System.Data.OleDb;
using System.IO;
using DataMaintainer.Models;
using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

public sealed record TaskOutcome(string Name, long RowsAffected, long? PreviewCount);

public static class DatabaseService
{
    // 依次尝试：ACE 16.0 → ACE 12.0 → Jet 4.0。
    // 前两个是 64 位/32 位都能装的 ACE；Jet 4.0 只有 32 位，但 Windows 自带，
    // 老 .mdb（Standard Jet DB）在没装 ACE 的机器上靠它就能连。
    private static readonly string[] AceProviders =
    {
        "Microsoft.ACE.OLEDB.16.0", "Microsoft.ACE.OLEDB.12.0", "Microsoft.Jet.OLEDB.4.0"
    };

    public static async Task<DbConnection> OpenAsync(TargetConfig target, CancellationToken ct)
    {
        if (target.IsAccess)
        {
            if (string.IsNullOrWhiteSpace(target.MdbPath))
                throw new InvalidOperationException("没有填写 Access 数据库文件路径。");
            if (!File.Exists(target.MdbPath))
                throw new FileNotFoundException($"找不到 Access 数据库文件：{target.MdbPath}");

            Exception? last = null;
            foreach (var provider in AceProviders)
            {
                var conn = new OleDbConnection(BuildOleDbConnectionString(target, provider));
                try
                {
                    await conn.OpenAsync(ct);
                    return conn;
                }
                catch (Exception ex)
                {
                    await conn.DisposeAsync();
                    last = ex;
                }
            }

            var bits = Environment.Is64BitProcess ? "x64" : "x86";
            throw new InvalidOperationException(
                $"无法打开 Access 数据库（当前程序是 {bits}）。\n" +
                "没装 ACE 的机器上，老 .mdb 请用 x86 版程序（自带 Jet 4.0 即可连）；" +
                "要用 x64 版就得装 Microsoft Access Database Engine 2016（x64）。\n" +
                "原始错误：" + last?.Message, last);
        }

        if (string.IsNullOrWhiteSpace(target.ConnectionString))
            throw new InvalidOperationException("没有填写 SQL Server 连接字符串。");

        var sql = new SqlConnection(target.ConnectionString);
        try
        {
            await sql.OpenAsync(ct);
            return sql;
        }
        catch
        {
            await sql.DisposeAsync();
            throw;
        }
    }

    public static string BuildOleDbConnectionString(TargetConfig target, string provider)
    {
        var cs = $"Provider={provider};Data Source={target.MdbPath};Persist Security Info=False;";
        if (!string.IsNullOrEmpty(target.MdbPassword))
            cs += $"Jet OLEDB:Database Password={target.MdbPassword};";
        return cs;
    }

    public static string DescribeServer(DbConnection conn) =>
        conn is SqlConnection sql
            ? $"SQL Server {sql.ServerVersion} / 数据库 {sql.Database}"
            : "Access 数据库";

    /// <summary>执行一个目标下的全部任务；任一失败则整批回滚。</summary>
    public static async Task<List<TaskOutcome>> ExecuteTasksAsync(
        TargetConfig target,
        IReadOnlyList<MaintenanceTask> tasks,
        int timeoutSeconds,
        Action<string> log,
        CancellationToken ct)
    {
        var outcomes = new List<TaskOutcome>();
        await using var conn = await OpenAsync(target, ct);

        // 1) 先统计预计影响行数（只读，不参与事务）
        var previews = new Dictionary<MaintenanceTask, long?>();
        foreach (var task in tasks)
        {
            if (string.IsNullOrWhiteSpace(task.PreviewSql)) continue;
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = SqlTemplate.Expand(task.PreviewSql);
                cmd.CommandTimeout = timeoutSeconds;
                var value = await cmd.ExecuteScalarAsync(ct);
                previews[task] = value is null or DBNull ? null : Convert.ToInt64(value);
                log($"预计影响行数：{previews[task]}（{task.Name}）");
            }
            catch (Exception ex)
            {
                previews[task] = null;
                log($"预览失败（不影响执行）：{task.Name} - {ex.Message}");
            }
        }

        // 2) 单事务执行，全部成功才提交
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            foreach (var task in tasks)
            {
                ct.ThrowIfCancellationRequested();
                var sql = SqlTemplate.Expand(task.Sql);
                log($"执行：{task.Name}");

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.CommandTimeout = timeoutSeconds;
                var affected = await cmd.ExecuteNonQueryAsync(ct);

                outcomes.Add(new TaskOutcome(task.Name, affected, previews.GetValueOrDefault(task)));
                log($"完成 {task.Name}，受影响 {affected} 行");
            }

            await tx.CommitAsync(ct);
            return outcomes;
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(CancellationToken.None); } catch { /* 忽略回滚异常 */ }
            log("执行出错，已回滚本次全部改动：" + ex.Message);
            throw;
        }
    }

    /// <summary>连接测试，返回服务器信息。</summary>
    public static async Task<string> TestAsync(TargetConfig target, int timeoutSeconds, CancellationToken ct)
    {
        await using var conn = await OpenAsync(target, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = timeoutSeconds;
        if (conn is SqlConnection)
        {
            cmd.CommandText = "SELECT @@VERSION";
            var version = Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Split('\n')[0].Trim();
            return version ?? DescribeServer(conn);
        }

        // Access：MSysObjects 在某些 Jet 配置下不允许读，读不到就退一步查业务表
        string table = "mup_licence";
        try
        {
            var first = target.Tasks.FirstOrDefault(t => t.Action == "Delete") ?? target.Tasks.FirstOrDefault();
            if (first is not null) table = first.Name.Replace("清空 ", "").Trim();
        }
        catch { /* 忽略 */ }

        try
        {
            cmd.CommandText = "SELECT COUNT(*) FROM MSysObjects";
            var tables = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0L);
            return $"Access 连接正常，系统表 {tables} 行";
        }
        catch
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM [{table}]";
            var rows = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0L);
            return $"Access 连接正常，[{table}] 现有 {rows} 行";
        }
    }

    public static string? GetSqlDatabaseName(string connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            return string.IsNullOrWhiteSpace(builder.InitialCatalog) ? null : builder.InitialCatalog;
        }
        catch
        {
            return null;
        }
    }
}
