using System.IO;
using DataMaintainer.Models;
using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

public static class BackupService
{
    /// <summary>备份目录：目标里单独指定优先，否则 备份根目录\目标名。</summary>
    public static string ResolveDirectory(AppConfig config, TargetConfig target)
    {
        string dir;
        if (!string.IsNullOrWhiteSpace(target.BackupDirectory))
        {
            dir = Environment.ExpandEnvironmentVariables(target.BackupDirectory.Trim());
            if (!Path.IsPathRooted(dir)) dir = Path.Combine(ConfigService.BaseDirectory, dir);
        }
        else
        {
            var root = Environment.ExpandEnvironmentVariables(config.BackupRoot.Trim());
            if (!Path.IsPathRooted(root)) root = Path.Combine(ConfigService.BaseDirectory, root);
            dir = Path.Combine(root, SafeName(target.Name, target.IsAccess ? "Access" : "SQLServer"));
        }

        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// SQL Server 目标的备份目录：本机路径服务器写不了，所以「备份到」留空时
    /// 去问服务器自己的默认备份目录（InstanceDefaultBackupPath / 注册表 BackupDirectory）。
    /// 都读不到就明确报错，提示去填服务器端路径。
    /// </summary>
    public static async Task<string> ResolveSqlServerDirectoryAsync(TargetConfig target, CancellationToken ct)
    {
        await using var conn = new SqlConnection(target.ConnectionString);
        await conn.OpenAsync(ct);

        var queries = new[]
        {
            "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000))",
            "DECLARE @p nvarchar(4000); EXEC master.dbo.xp_instance_regread " +
            "N'HKEY_LOCAL_MACHINE', N'Software\\Microsoft\\MSSQLServer\\MSSQLServer', N'BackupDirectory', @p OUTPUT; " +
            "SELECT @p"
        };

        foreach (var sql in queries)
        {
            try
            {
                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
                var value = await cmd.ExecuteScalarAsync(ct) as string;
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
            catch
            {
                // 这条读不到就试下一条
            }
        }

        throw new InvalidOperationException(
            "SQL Server 目标的「备份到」是空的，而且读不到服务器的默认备份目录。\n" +
            "请在「设置… → 备份到」里填一个服务器自己能写的路径，例如 D:\\DataMaintainerBackup\\库名（不能填本机路径）。");
    }

    /// <summary>问服务器：这个目录在服务器那边存不存在（用来识破填成本机路径的情况）。查不到就当作可见，不拦。</summary>
    public static async Task<bool> SqlServerCanSeeDirectoryAsync(TargetConfig target, string directory, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(target.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("DECLARE @r int; EXEC master.dbo.xp_fileexist @p, @r OUTPUT; SELECT @r", conn)
            {
                CommandTimeout = 60
            };
            cmd.Parameters.AddWithValue("@p", directory.TrimEnd('\\'));
            var value = await cmd.ExecuteScalarAsync(ct);
            return value != null && value != DBNull.Value && Convert.ToInt32(value) > 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>SQL Server 全库备份（BACKUP DATABASE），返回备份文件路径。</summary>
    public static async Task<string> BackupSqlServerAsync(
        TargetConfig target,
        string directory,
        int timeoutSeconds,
        Action<string> log,
        CancellationToken ct)
    {
        var db = DatabaseService.GetSqlDatabaseName(target.ConnectionString)
                 ?? throw new InvalidOperationException("连接字符串里没有指定 Database，无法做整库备份。");

        var file = Path.Combine(directory, $"{SafeName(db, "db")}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.bak");
        var sql = $"BACKUP DATABASE [{db.Replace("]", "]]")}] TO DISK = N'{file}' " +
                  "WITH INIT, CHECKSUM, FORMAT, NAME = N'定时维护自动备份', STATS = 25";

        await using var conn = new SqlConnection(target.ConnectionString);
        await conn.OpenAsync(ct);
        conn.InfoMessage += (_, e) =>
        {
            foreach (SqlError err in e.Errors)
                log("    " + err.Message.Trim());
        };

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = Math.Max(timeoutSeconds, 600) };
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex) when (ex.Number == 3201 || ex.Number == 5120)
        {
            throw new InvalidOperationException(
                $"服务器写不了这个备份路径：\n{file}\n\n" +
                "本机路径服务器是看不到的。请在「设置… → 备份到」填服务器端路径，例如 D:\\DataMaintainerBackup\\库名；" +
                "或者清空它，让程序自动用服务器的默认备份目录。", ex);
        }

        if (File.Exists(file))
            log($"备份文件：{file}（{new FileInfo(file).Length / 1024 / 1024} MB）");
        else
            log($"备份已由服务器生成，路径为服务器端：{file}（本地看不到该文件，请按服务器路径取回）");

        return file;
    }

    /// <summary>Access（mdb/accdb）整文件快照，返回备份文件路径。</summary>
    public static string BackupAccess(TargetConfig target, string directory)
    {
        if (!File.Exists(target.MdbPath))
            throw new FileNotFoundException($"找不到 Access 数据库文件：{target.MdbPath}");

        var ext = Path.GetExtension(target.MdbPath);
        var name = SafeName(Path.GetFileNameWithoutExtension(target.MdbPath), "access");
        var dest = Path.Combine(directory, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss_fff}{ext}");

        // 允许其他进程以共享方式打开时依然复制；独占打开时会被系统拒绝
        using (var input = new FileStream(target.MdbPath, FileMode.Open, FileAccess.Read,
                   FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
        using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
        {
            input.CopyTo(output);
        }

        return dest;
    }

    /// <summary>
    /// SQL Server 的备份文件在服务器上，本地删不到，得让服务器自己清理：
    /// 先列目录里的 .bak，保留最新 keep 个，再删掉早于第 keep 个的备份。
    /// </summary>
    public static async Task ApplySqlRetentionAsync(
        TargetConfig target,
        string serverDirectory,
        int keep,
        Action<string> log,
        CancellationToken ct)
    {
        if (keep <= 0) return;

        try
        {
            await using var conn = new SqlConnection(target.ConnectionString);
            await conn.OpenAsync(ct);

            // 一次只删最旧的 1 份：先读它的真实备份完成时间（RESTORE HEADERONLY），
            // 再用「完成时间 +1 秒」当分界调 xp_delete_file。这样不会连带删掉更新的那份。
            for (var round = 0; round < 100; round++)
            {
                var files = await ListServerBakAsync(conn, serverDirectory, ct);
                if (files.Count <= keep) break;

                var oldest = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).First();
                var finish = await ReadBackupFinishAsync(conn, serverDirectory, oldest, ct);
                if (finish is null)
                {
                    log($"读不到备份时间，停止清理：{oldest}");
                    break;
                }

                var before = files.Count;
                await DeleteOlderThanAsync(conn, serverDirectory, finish.Value.AddSeconds(1), ct);
                var after = await ListServerBakAsync(conn, serverDirectory, ct);
                if (after.Count == before)
                {
                    log($"服务器不让删这个备份文件，停止清理：{oldest}");
                    break;
                }
            }

            var left = (await ListServerBakAsync(conn, serverDirectory, ct)).Count;
            log($"服务器端备份目录现有 {left} 个 .bak，保留策略 {keep} 份（{serverDirectory}）。");
        }
        catch (Exception ex)
        {
            log($"服务器端旧备份清理失败（备份本身已完成，可手动清理）：{ex.Message}");
        }
    }

    private static string SqlLiteral(string value) => value.Replace("'", "''");

    private static async Task<List<string>> ListServerBakAsync(
        SqlConnection conn,
        string serverDirectory,
        CancellationToken ct)
    {
        var dir = SqlLiteral(serverDirectory);
        var sql = $"""
            SET NOCOUNT ON;
            IF OBJECT_ID('tempdb..#baklist') IS NOT NULL DROP TABLE #baklist;
            CREATE TABLE #baklist (name nvarchar(4000), depth int, isfile bit);
            INSERT INTO #baklist EXEC master.dbo.xp_dirtree N'{dir}', 1, 1;
            SELECT name FROM #baklist WHERE isfile = 1 AND name LIKE '%.bak';
            """;

        var list = new List<string>();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(reader.GetString(0));
        return list;
    }

    private static async Task<DateTime?> ReadBackupFinishAsync(
        SqlConnection conn,
        string serverDirectory,
        string fileName,
        CancellationToken ct)
    {
        var full = SqlLiteral(Path.Combine(serverDirectory, fileName));
        try
        {
            await using var cmd = new SqlCommand($"RESTORE HEADERONLY FROM DISK = N'{full}'", conn)
            {
                CommandTimeout = 120
            };
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var idx = -1;
            for (var i = 0; i < reader.FieldCount; i++)
            {
                if (string.Equals(reader.GetName(i), "BackupFinishDate", StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }

            if (idx < 0 || !await reader.ReadAsync(ct) || reader.IsDBNull(idx)) return null;
            return Convert.ToDateTime(reader.GetValue(idx));
        }
        catch
        {
            return null;
        }
    }

    private static async Task DeleteOlderThanAsync(
        SqlConnection conn,
        string serverDirectory,
        DateTime cutoff,
        CancellationToken ct)
    {
        var dir = SqlLiteral(serverDirectory);
        var ts = cutoff.ToString("yyyy-MM-dd HH:mm:ss");
        var sql = $"EXEC master.dbo.xp_delete_file 0, N'{dir}', N'bak', '{ts}'";
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>只保留最近 keep 份备份，其余按时间从旧到新删除。</summary>
    public static void ApplyRetention(string directory, string pattern, int keep, Action<string> log)
    {
        if (keep <= 0 || !Directory.Exists(directory)) return;

        var files = new DirectoryInfo(directory)
            .GetFiles(pattern)
            .OrderByDescending(f => f.CreationTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in files.Skip(keep))
        {
            try
            {
                file.Delete();
                log($"清理过期备份：{file.Name}");
            }
            catch (Exception ex)
            {
                log($"过期备份删除失败 {file.Name}：{ex.Message}");
            }
        }

        log($"当前保留 {Math.Min(files.Count, keep)}/{keep} 份备份（{pattern}）");
    }

    public static string SafeName(string raw, string fallback)
    {
        var name = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Replace('\\', '_').Replace('/', '_');
        return name.Length > 60 ? name[..60] : name;
    }
}
