using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using DataMaintainer.Models;

namespace DataMaintainer.Services;

/// <summary>检查到的新版本信息。</summary>
public sealed record UpdateInfo(string Version, string Url, string Notes);

/// <summary>
/// 在线升级：从 GitHub Releases 或自定义 update.json 取版本信息，下载 zip，
/// 然后用一个临时 PowerShell 脚本在自己退出后覆盖文件并重启。
/// </summary>
public static class UpdateService
{
    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

    public static string VersionText => CurrentVersion.ToString(3);

    /// <summary>"v1.1.0" / "1.1.0-beta" 这类字符串取出版本号。</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().TrimStart('v', 'V');
        var digits = new StringBuilder();
        foreach (var ch in s)
        {
            if (char.IsDigit(ch) || ch == '.') digits.Append(ch);
            else if (digits.Length > 0) break;
        }

        var parts = digits.ToString().Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var nums = new int[Math.Min(parts.Length, 3)];
        for (var i = 0; i < nums.Length; i++)
            if (!int.TryParse(parts[i], out nums[i])) return null;

        return nums.Length switch
        {
            1 => new Version(nums[0], 0),
            2 => new Version(nums[0], nums[1]),
            _ => new Version(nums[0], nums[1], nums[2])
        };
    }

    public static Task<UpdateInfo?> CheckAsync(UpdateSettings settings, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(settings.ManifestUrl))
            return FromManifestAsync(settings, ct);

        var repo = string.IsNullOrWhiteSpace(settings.Repository)
            ? UpdateSettings.DefaultRepository
            : settings.Repository.Trim().Trim('/');

        return FromGitHubAsync(settings, repo, ct);
    }

    private static HttpClient NewClient(UpdateSettings settings, TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DataMaintainer-Updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        if (!string.IsNullOrWhiteSpace(settings.Token))
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", settings.Token.Trim());
        return client;
    }

    private static async Task<UpdateInfo?> FromGitHubAsync(UpdateSettings settings, string repo, CancellationToken ct)
    {
        var url = $"https://api.github.com/repos/{repo}/releases/latest";

        using var client = NewClient(settings, TimeSpan.FromSeconds(30));
        using var resp = await client.GetAsync(url, ct);

        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException(
                $"还取不到升级包：{repo} 上还没有已发布的 Release（或仓库不是公开的，公开仓库才能直接升级）。");

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"读取 GitHub 版本信息失败：HTTP {(int)resp.StatusCode}。");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";

        string? zip = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                var dl = asset.TryGetProperty("browser_download_url", out var d) ? d.GetString() : null;
                if (string.IsNullOrWhiteSpace(dl)) continue;
                zip = dl;
                if (name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)) break;
            }
        }

        if (string.IsNullOrWhiteSpace(zip))
            throw new InvalidOperationException(
                $"版本 {tag} 里没有找到 .zip 升级包。请把 win-x64 的 zip 作为 Release 附件上传。");

        return new UpdateInfo(tag ?? "", zip, notes);
    }

    private static async Task<UpdateInfo?> FromManifestAsync(UpdateSettings settings, CancellationToken ct)
    {
        using var client = NewClient(settings, TimeSpan.FromSeconds(30));
        using var resp = await client.GetAsync(settings.ManifestUrl.Trim(), ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"读取升级清单失败：HTTP {(int)resp.StatusCode}。");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
        var url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        var notes = root.TryGetProperty("notes", out var n) ? n.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("升级清单格式不对，需要 { \"version\": \"1.1.0\", \"url\": \"https://...zip\" }。");

        return new UpdateInfo(version, url, notes);
    }

    /// <summary>下载升级包到 destZip，progress 回报 0~100。</summary>
    public static async Task DownloadAsync(UpdateInfo info, string destZip, IProgress<double>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destZip)!);

        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DataMaintainer-Updater");

        using var resp = await client.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1L;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(destZip);

        var buffer = new byte[81920];
        long read = 0;
        int n;
        while ((n = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            read += n;
            if (total > 0) progress?.Report(read * 100.0 / total);
        }
    }

    /// <summary>
    /// 生成并启动替换脚本：等本进程退出 → 解压覆盖程序目录 → 重启程序 → 清理临时文件。
    /// 调用后应立即关闭程序。
    /// </summary>
    public static string ApplyAndRestart(string zipPath, LogService log)
    {
        var exePath = Environment.ProcessPath
                      ?? Path.Combine(AppContext.BaseDirectory, "DataMaintainer.exe");
        var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var scriptDir = Path.Combine(Path.GetTempPath(), "DataMaintainerUpdate");
        Directory.CreateDirectory(scriptDir);

        var scriptPath = Path.Combine(scriptDir, $"apply-{DateTime.Now:yyyyMMddHHmmss}.ps1");
        var logPath = Path.Combine(scriptDir, "apply.log");
        string Q(string s) => "'" + s.Replace("'", "''") + "'";

        var script = $$"""
            $ErrorActionPreference = 'Continue'
            $logFile = {{Q(logPath)}}
            function Note($m) { Add-Content -LiteralPath $logFile -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding utf8 }
            Note "开始升级：等待进程 {{Environment.ProcessId}} 退出"

            $targetPid = {{Environment.ProcessId}}
            for ($i = 0; $i -lt 240; $i++) {
                if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 500
            }
            Start-Sleep -Milliseconds 800
            Note "旧进程已退出，准备解压"

            # 升级包里的 config.json 是空白模板，绝不能覆盖用户已填好的配置
            $cfg = Join-Path {{Q(installDir)}} 'config.json'
            $cfgBak = Join-Path {{Q(scriptDir)}} 'config.before-upgrade.json'
            if (Test-Path -LiteralPath $cfg) {
                Copy-Item -LiteralPath $cfg -Destination $cfgBak -Force
                Note "已备份现有 config.json"
            } else {
                Note "没有现有 config.json（首次安装），保留包里的空白模板"
            }

            $ok = $false
            try {
                Expand-Archive -LiteralPath {{Q(zipPath)}} -DestinationPath {{Q(installDir)}} -Force
                $ok = $true
                Note "Expand-Archive 完成"
            } catch {
                Note ("Expand-Archive 失败：" + $_.Exception.Message + "，改用 tar")
            }

            if (-not $ok) {
                & tar.exe -xf {{Q(zipPath)}} -C {{Q(installDir)}}
                if ($LASTEXITCODE -eq 0) { $ok = $true; Note "tar 解压完成" } else { Note "tar 也失败了，退出码 $LASTEXITCODE" }
            }

            if ($ok) {
                if (Test-Path -LiteralPath $cfgBak) {
                    Copy-Item -LiteralPath $cfgBak -Destination $cfg -Force
                    Note "已恢复原有 config.json（升级不动配置）"
                }
                Start-Process -FilePath {{Q(exePath)}} -WorkingDirectory {{Q(installDir)}}
                Note "已重新启动程序"
            } else {
                Note "升级失败，请手动把 zip 解压覆盖到 " + {{Q(installDir)}}
            }

            Start-Sleep -Seconds 3
            if ($ok) { Remove-Item -LiteralPath {{Q(zipPath)}} -Force -ErrorAction SilentlyContinue }
            Remove-Item -LiteralPath {{Q(scriptPath)}} -Force -ErrorAction SilentlyContinue
            """;

        File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
        log.Write($"升级脚本已生成：{scriptPath}");

        // PowerShell 7 的 Expand-Archive 支持 -LiteralPath；没有就退回系统自带的 5.1（脚本里会改用 tar）
        var shell = File.Exists(@"C:\Program Files\PowerShell\7\pwsh.exe")
            ? @"C:\Program Files\PowerShell\7\pwsh.exe"
            : "powershell.exe";

        Process.Start(new ProcessStartInfo(
            shell,
            $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });

        log.Write("程序即将退出，退出后会自动替换文件并重启；升级日志：" + logPath);
        Application.Current.Shutdown();
        return scriptPath;
    }
}
