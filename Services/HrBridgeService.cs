using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DataMaintainer.Models;

namespace DataMaintainer.Services;

/// <summary>
/// 和 HR 客户端（老大发 Delphi 程序 client.ex）打交道的桥：
/// 只能"把「打卡记录日常处理」窗口叫到最前"，不能代点里面的「处理」——它没有 UIA/无障碍树、没有菜单、
/// 也不接受投递消息，任何"替用户点"的路子都会在别的机器上失效，所以这里只做安全的联动 + 事后的对账。
/// </summary>
public static class HrBridgeService
{
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    public sealed class HrResult
    {
        public bool Ok { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>HR 客户端是否在跑。</summary>
    public static bool IsClientRunning(string processName)
    {
        try
        {
            return Process.GetProcessesByName(Path.GetFileNameWithoutExtension(processName))
                .Any(p => p.MainWindowHandle != IntPtr.Zero || true);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 打开（没开就先启动）HR 客户端的「打卡记录日常处理」，并把它摆到最前面。
    /// 只做窗口级动作，不点任何业务按钮。
    /// </summary>
    public static HrResult BringUpProcessWindow(AppConfig config)
    {
        var a = config.Attendance;
        var started = false;

        if (!IsClientRunning(a.HrProcessName))
        {
            if (string.IsNullOrWhiteSpace(a.HrLauncher) || !System.IO.File.Exists(a.HrLauncher))
                return new HrResult
                {
                    Ok = false,
                    Message = $"HR 客户端没在运行，启动器也找不到：{a.HrLauncher}\n请到「设置 → 考勤与采集」里把 oclient.exe 的路径填对。"
                };

            try
            {
                Process.Start(new ProcessStartInfo(a.HrLauncher!)
                {
                    WorkingDirectory = System.IO.Path.GetDirectoryName(a.HrLauncher!) ?? "",
                    UseShellExecute = true
                });
                started = true;
            }
            catch (Exception ex)
            {
                return new HrResult { Ok = false, Message = "启动 HR 客户端失败：" + ex.Message };
            }
        }

        var hwnd = IntPtr.Zero;
        var deadline = DateTime.Now.AddSeconds(started ? 40 : 3);
        while (DateTime.Now < deadline)
        {
            hwnd = FindWindow(a.HrFormClass, null);
            if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd)) break;
            hwnd = FindWindow(a.HrFormClass, a.HrFormTitle);
            if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd)) break;
            hwnd = FindWindow(null, a.HrFormTitle);
            if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd)) break;
            Thread.Sleep(600);
        }

        if (hwnd == IntPtr.Zero)
            return new HrResult
            {
                Ok = false,
                Message = started
                    ? "HR 客户端起来了，但没找到「打卡记录日常处理」窗口。请在里面从菜单打开一次，之后本工具就能直接叫出来。"
                    : "没找到「打卡记录日常处理」窗口：请在 HR 里从菜单打开一次这个界面，再点本站的「处理」。"
            };

        ShowWindow(hwnd, SW_RESTORE);
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);

        return new HrResult
        {
            Ok = true,
            Message = started
                ? "已启动 HR 客户端，并把「打卡记录日常处理」摆到最前面。"
                : "已把 HR 的「打卡记录日常处理」摆到最前面。"
        };
    }

    /// <summary>当天对账：我们算出的出勤人 vs HR 日台帐（timer_list）里有几个人。</summary>
    public sealed class ReconcileResult
    {
        public string Day { get; init; } = "";
        public int OurPersons { get; init; }
        public int HrRows { get; init; }
        public List<string> Missing { get; init; } = new();
        public string LastProcess { get; init; } = "";
        public string Error { get; init; } = "";

        public string Summary => Error != ""
            ? Error
            : $"我们算出今天出勤 {OurPersons:N0} 人；HR 日台帐 {HrRows:N0} 行；" +
              (Missing.Count == 0 ? "名单对得上。" : $"有 {Missing.Count:N0} 人还没进台账。");
    }

    public static async Task<ReconcileResult> ReconcileAsync(AppConfig config, string day, CancellationToken ct)
    {
        var cs = AttendanceService.ResolveConnectionString(config);
        if (string.IsNullOrWhiteSpace(cs))
            return new ReconcileResult { Day = day, Error = "没配置考勤数据库连接。" };

        try
        {
            var summary = await AttendanceService.DaySummaryAsync(cs, day, day, config.Attendance, ct);
            var ourSet = summary
                .Where(r => !string.IsNullOrWhiteSpace(r.EmpId))
                .Select(r => r.EmpId.Trim())
                .Distinct()
                .ToList();

            var ledger = await AttendanceService.LedgerAsync(cs, day, ct);
            var ledgerEmp = await LedgerEmployeesAsync(cs, day, ct);

            var missing = ourSet.Where(e => !ledgerEmp.Contains(e)).Take(30).ToList();

            return new ReconcileResult
            {
                Day = day,
                OurPersons = ourSet.Count,
                HrRows = ledger.Rows,
                Missing = missing,
                LastProcess = ledger.LastProcess
            };
        }
        catch (Exception ex)
        {
            return new ReconcileResult { Day = day, Error = "对账失败：" + ex.Message };
        }
    }

    private static async Task<HashSet<string>> LedgerEmployeesAsync(string cs, string day, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(
            "select distinct isnull(emp_id,'') from timer_list where class_date = @d", conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@d", day);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            if (!string.IsNullOrWhiteSpace(id)) set.Add(id);
        }
        return set;
    }
}

