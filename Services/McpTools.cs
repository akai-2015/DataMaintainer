using System.Text.Json;

namespace DataMaintainer.Services;

/// <summary>MCP 工具清单（tools/list 用）。描述写清楚，智能体才知道什么时候该调。</summary>
public static class McpTools
{
    private static object T(string name, string desc, object props, string[]? required = null) => new
    {
        name,
        description = desc,
        inputSchema = new
        {
            type = "object",
            properties = props,
            required = required ?? Array.Empty<string>()
        }
    };

    private static object S(string type, string desc) => new { type, description = desc };

    public static object[] Describe() => new[]
    {
        T("attendance_devices", "查 5 台中控考勤机的在线状态，以及每台今天/近 7 天采到多少条打卡、最后一条打卡时间。", new { }),
        T("attendance_stats", "查打卡正本的总体情况：近 7 天条数、今日条数、最新一条打卡日期。", new { }),
        T("attendance_punches", "查某一天的打卡明细（最多 500 条），含工号、姓名、部门、卡号、打卡时刻、设备。",
            new { day = S("string", "日期 yyyyMMdd，默认今天") }),
        T("attendance_summary", "按「人 × 日」处理打卡：首次/末次打卡、工时、迟到早退缺卡，返回汇总和逐人明细。这是入账前看的核对结果。",
            new
            {
                days = S("integer", "往前几天含今天，默认 7，范围 1-31"),
                from = S("string", "起始日 yyyyMMdd（优先于 days）"),
                to = S("string", "结束日 yyyyMMdd（优先于 days）"),
                bad_only = S("string", "true 只看异常（迟到/早退/缺卡）")
            }),
        T("attendance_collect", "立刻跑一次采集：探活 5 台考勤机 + 核对打卡正本，返回每台机今天多少条。", new { }),
        T("hr_process_open", "把 HR 客户端的「打卡记录日常处理」窗口调出来并置于最前（生成日台帐要人在这个界面点「处理」）。", new { }),
        T("hr_reconcile", "对账：工具算出的当天出勤人数 vs HR 日台帐(timer_list) 行数，列出还没进台账的工号。",
            new { day = S("string", "日期 yyyyMMdd，默认今天") }),
        T("overtime_list", "查加班单列表（单号、部门、申请人、日期、起止、时长、人数、状态）。",
            new { status = S("string", "draft/submitted/approved/rejected/all，默认 all") }),
        T("overtime_stats", "加班单统计：本月张数、待审张数、已通过张数与合计小时。", new { })
    };
}
