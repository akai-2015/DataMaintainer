using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DataMaintainer.Models;
using DataMaintainer.Services;

namespace DataMaintainer.Views;

/// <summary>
/// 班次管理：维护「一天分几段、每段几点上下班、窗口多少分钟」，并拿一组打卡试算。
/// 数据直接读写 HR 的 timer_class_def（旧客户端「考勤班次」里是同一批），排班写 timer_class_emp。
/// </summary>
public partial class ShiftWindow : Window
{
    private readonly AppConfig _config;
    private readonly LogService? _log;
    private List<ShiftService.ShiftDef> _defs = new();
    private ShiftService.ShiftDef? _current;

    // 3 段的输入框（XAML 里段表是代码生成的，省 18 个控件声明）
    private readonly TextBox[] _beg = new TextBox[3];
    private readonly TextBox[] _end = new TextBox[3];
    private readonly TextBox[] _bb = new TextBox[3];
    private readonly TextBox[] _ba = new TextBox[3];
    private readonly TextBox[] _eb = new TextBox[3];
    private readonly TextBox[] _ea = new TextBox[3];

    public ShiftWindow(AppConfig config, LogService? log)
    {
        InitializeComponent();
        _config = config;
        _log = log;

        var today = DateTime.Today;
        FromPicker.SelectedDate = today;
        ToPicker.SelectedDate = today.AddDays(6);

        BuildSegRows();
        Loaded += async (_, _) => await InitAsync();
    }

    /// <summary>由日账页打开：返回 true 表示班次有改动（日账需要重算）。</summary>
    public bool Changed { get; private set; }

    private string Cs => AttendanceService.ResolveConnectionString(_config);

    // ---------- 段表（代码生成） ----------

    private void BuildSegRows()
    {
        SegHost.Children.Clear();

        var head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        AddCols(head);
        string[] heads = { "段", "上班", "下班", "上班窗口 前/后（分钟）", "下班窗口 前/后（分钟）" };
        var spans = new[] { 0, 1, 2, 3, 5 };
        for (var i = 0; i < heads.Length; i++)
        {
            var tb = new TextBlock
            {
                Text = heads[i],
                FontSize = 11,
                Foreground = (Brush)FindResource("TextMuted"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(tb, spans[i]);
            if (spans[i] == 3) Grid.SetColumnSpan(tb, 2);
            if (spans[i] == 5) Grid.SetColumnSpan(tb, 2);
            head.Children.Add(tb);
        }
        SegHost.Children.Add(head);

        for (var i = 0; i < 3; i++)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            AddCols(row);

            var no = new TextBlock
            {
                Text = $"第 {i + 1} 段",
                FontSize = 12,
                Foreground = (Brush)FindResource("TextSoft"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(no, 0);
            row.Children.Add(no);

            _beg[i] = MakeBox(row, 1, "0800");
            _end[i] = MakeBox(row, 2, "1200");
            _bb[i] = MakeBox(row, 3, "60");
            _ba[i] = MakeBox(row, 4, "60");
            _eb[i] = MakeBox(row, 5, "60");
            _ea[i] = MakeBox(row, 6, "60");

            SegHost.Children.Add(row);
        }

        var tip = new TextBlock
        {
            Text = "第 1 段必填；第 2、3 段留空表示这一天只有那么多段（例：只有上午 08:00-12:00 就只填第 1 段）。",
            FontSize = 11,
            Foreground = (Brush)FindResource("TextMuted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        SegHost.Children.Add(tip);
    }

    private static void AddCols(Grid g)
    {
        // 段号窄、其余按比例铺满，改窗口大小时输入框跟着变宽（固定像素在 4K 屏上会显得很小）
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        for (var i = 0; i < 2; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 4; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
    }

    private static TextBox MakeBox(Grid row, int col, string tip)
    {
        var tb = new TextBox
        {
            Height = 30,
            Padding = new Thickness(8, 4, 8, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = tip,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12.5
        };
        Grid.SetColumn(tb, col);
        row.Children.Add(tb);
        return tb;
    }

    // ---------- 初始化 ----------

    private async Task InitAsync()
    {
        await LoadShiftsAsync();
        await LoadDeptsAsync();
        await LoadGroupsAsync();
    }

    private async Task LoadShiftsAsync()
    {
        try
        {
            PushStatus("正在读班次表…");
            _defs = await ShiftService.LoadAsync(Cs, CancellationToken.None);
            ShiftGrid.ItemsSource = _defs;
            ListCount.Text = $"{_defs.Count} 个班次";
            PushStatus($"读到 {_defs.Count} 个班次（timer_class_def）");

            var keep = _current?.ClassId;
            var pick = _defs.FirstOrDefault(d => d.ClassId == keep) ?? _defs.FirstOrDefault(d => d.ClassId == "1")
                       ?? _defs.FirstOrDefault();
            if (pick is not null) ShiftGrid.SelectedItem = pick;
        }
        catch (Exception ex)
        {
            PushStatus("读班次失败：" + ex.Message);
            _log?.Write("[班次] 读取失败：" + ex.Message);
        }
    }

    public sealed class DeptItem
    {
        public string Id { get; init; } = "";
        public string Text { get; init; } = "";
    }

    private async Task LoadDeptsAsync()
    {
        var items = new List<DeptItem> { new() { Id = "", Text = "（先选部门）" } };
        try
        {
            if (!string.IsNullOrWhiteSpace(Cs))
            {
                var depts = await OvertimeService.ActiveByDeptAsync(Cs, CancellationToken.None);
                items.AddRange(depts.Select(d => new DeptItem { Id = d.DeptId, Text = $"{d.DeptName}（{d.Count} 人）" }));
            }
        }
        catch (Exception ex)
        {
            PushStatus("读部门失败：" + ex.Message);
        }
        DeptCombo.ItemsSource = items;
        DeptCombo.SelectedIndex = 0;
    }

    // ---------- 选中 → 填表 ----------

    private void ShiftGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ShiftGrid.SelectedItem is not ShiftService.ShiftDef def) return;
        _current = def.Clone();
        Fill(_current);
    }

    private void Fill(ShiftService.ShiftDef def)
    {
        IdBox.Text = def.ClassId;
        NameBox.Text = def.Name;
        NoteBox.Text = def.Note;
        StopBox.IsChecked = def.Stopped;

        for (var i = 0; i < 3; i++)
        {
            var seg = i < def.Segs.Count ? def.Segs[i] : null;
            _beg[i].Text = seg is null ? "" : ShiftService.ShiftDef.Hhmm4(seg.Beg);
            _end[i].Text = seg is null ? "" : ShiftService.ShiftDef.Hhmm4(seg.End);
            _bb[i].Text = seg is null ? "" : seg.BegBefore.ToString();
            _ba[i].Text = seg is null ? "" : seg.BegAfter.ToString();
            _eb[i].Text = seg is null ? "" : seg.EndBefore.ToString();
            _ea[i].Text = seg is null ? "" : seg.EndAfter.ToString();
        }

        StopButton.Content = def.Stopped ? "启用" : "停用";
        EditHint.Text = $"{def.ClassId} · {def.Name}：{def.SegCountText}，计划 {def.PlanMinutes / 60.0:0.#} 小时/天";
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var id = NextId();
        var def = new ShiftService.ShiftDef
        {
            ClassId = id,
            Name = "新班次",
            Segs = new List<ShiftService.Seg>
            {
                new(8 * 60, 12 * 60, 60, 60, 60, 60),
                new(13 * 60 + 30, 17 * 60 + 30, 60, 60, 60, 60)
            }
        };
        _current = def;
        Fill(def);
        ShiftGrid.SelectedItem = null;
        PushStatus($"已建草稿：编号 {id}，填好时段后点「保存」");
    }

    private string NextId()
    {
        var n = 200;
        while (_defs.Any(d => d.ClassId == n.ToString())) n++;
        return n.ToString();
    }

    // ---------- 保存 ----------

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var def = Gather();
        if (def is null) return;

        try
        {
            PushStatus("正在保存…");
            var err = await ShiftService.SaveAsync(Cs, def, CancellationToken.None);
            if (err != "")
            {
                PushStatus(err);
                MessageBox.Show(this, err, "保存班次", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Changed = true;
            _current = def;
            var keep = def.ClassId;
            await LoadShiftsAsync();
            var again = _defs.FirstOrDefault(d => d.ClassId == keep);
            if (again is not null)
            {
                ShiftGrid.SelectedItem = again;
                Fill(again);
            }
            PushStatus($"已保存班次 {def.ClassId}（{def.Name}）：{def.SegCountText}");
            _log?.Write($"[班次] 保存 {def.ClassId} {def.Name}：{def.Brief}，窗口 {WindowText(def)}");
        }
        catch (Exception ex)
        {
            PushStatus("保存失败：" + ex.Message);
            MessageBox.Show(this, ex.Message, "保存班次失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string WindowText(ShiftService.ShiftDef d) =>
        string.Join(" / ", d.Segs.Select(s => $"{ShiftService.ShiftDef.Hm(s.Beg)}[{s.BegBefore},{s.BegAfter}]" +
                                             $"-{ShiftService.ShiftDef.Hm(s.End)}[{s.EndBefore},{s.EndAfter}]"));

    private ShiftService.ShiftDef? Gather()
    {
        var id = IdBox.Text.Trim();
        if (id == "")
        {
            MessageBox.Show(this, "班次编号不能为空。", "班次", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        var segs = new List<ShiftService.Seg>();
        for (var i = 0; i < 3; i++)
        {
            var begRaw = _beg[i].Text.Trim();
            var endRaw = _end[i].Text.Trim();
            if (begRaw == "" && endRaw == "")
            {
                if (i == 0)
                {
                    MessageBox.Show(this, "第 1 段的上班/下班时间必须填。", "班次", MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return null;
                }
                continue;
            }

            var beg = AttendanceService.ParseClock(begRaw, -2);
            var end = AttendanceService.ParseClock(endRaw, -2);
            if (beg < 0 || end < 0)
            {
                MessageBox.Show(this, $"第 {i + 1} 段的时间填不对：上班「{begRaw}」下班「{endRaw}」。写 0800 或 08:00。",
                    "班次", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
            // 跨零点的段：下班写 0000 就是夜里 24:00；20:00-02:00 这种 end<beg 顺延到第二天
            if (end == 0 && beg > 0) end = 1440;
            else if (end > 0 && end < beg)
            {
                if (beg < 12 * 60)
                {
                    MessageBox.Show(this, $"第 {i + 1} 段 {begRaw}-{endRaw}：上午开始却比下班还晚，" +
                        "跨零点的段要写成 20:00-0000 或 20:00-0200。", "班次", MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return null;
                }
                end += 1440;
            }

            if (end <= beg)
            {
                MessageBox.Show(this, $"第 {i + 1} 段下班时间要晚于上班时间。", "班次", MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return null;
            }

            segs.Add(new ShiftService.Seg(beg, end, IntOf(_bb[i], 60), IntOf(_ba[i], 60),
                IntOf(_eb[i], 60), IntOf(_ea[i], 60)));
        }

        return new ShiftService.ShiftDef
        {
            ClassId = id,
            Name = NameBox.Text.Trim() == "" ? id : NameBox.Text.Trim(),
            Note = NoteBox.Text.Trim(),
            Stopped = StopBox.IsChecked == true,
            Segs = segs
        };
    }

    private static int IntOf(TextBox box, int fallback) =>
        int.TryParse(box.Text.Trim(), out var v) ? Math.Clamp(v, 0, 720) : fallback;

    // ---------- 停用 / 启用 ----------

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        var want = !(ShiftGrid.SelectedItem is ShiftService.ShiftDef d && d.Stopped);
        try
        {
            await ShiftService.SetStoppedAsync(Cs, _current.ClassId, want, CancellationToken.None);
            Changed = true;
            var keep = _current.ClassId;
            await LoadShiftsAsync();
            var again = _defs.FirstOrDefault(x => x.ClassId == keep);
            if (again is not null)
            {
                ShiftGrid.SelectedItem = again;
                Fill(again);
            }
            PushStatus($"{keep} 已{(want ? "停用（不再参与自动匹配）" : "启用")}");
        }
        catch (Exception ex)
        {
            PushStatus("改状态失败：" + ex.Message);
        }
    }

    // ---------- 试算 ----------

    private void Try_Click(object sender, RoutedEventArgs e)
    {
        var def = Gather();
        if (def is null) return;

        var times = ParseTimes(PunchBox.Text);
        if (times.Count == 0)
        {
            TryText.Text = "没解析出打卡时间。写「0755 1200 1332」或「07:55,12:00,13:32」。";
            return;
        }

        var m = ShiftService.Match(def, times, _config.Attendance.GraceMinutes);
        var cards = string.Join(" ", times.OrderBy(x => x).Select(T));
        var sb = new StringBuilder();
        sb.AppendLine($"{def.SegCountText} · 持卡 {m.Punches} 次（{cards}）");
        for (var i = 0; i < m.Segs.Count; i++)
        {
            var s = def.Segs[i];
            var (on, off) = m.Segs[i];
            sb.Append($"第 {i + 1} 段 {ShiftService.ShiftDef.Hm(s.Beg)}-{ShiftService.ShiftDef.Hm(s.End)}：" +
                      $"上班 {(on == "" ? "缺" : T(OnMin(on)))}，下班 {(off == "" ? "缺" : T(OnMin(off)))}" +
                      $"（上班窗口 {ShiftService.ShiftDef.Hm(Math.Max(0, s.Beg - s.BegBefore))}~{ShiftService.ShiftDef.Hm(s.Beg + s.BegAfter)}）\n");
        }
        sb.Append($"有效卡 {m.Used.Count} 张");
        if (m.Unused.Count > 0) sb.Append($"；无效卡 {m.Unused.Count} 张：{m.UnusedText}（不参与工时）");
        else sb.Append("；没有无效卡");
        sb.Append($"\n工时 {(m.Total / 60.0):0.00} h，迟到 {(m.Late > 0 ? m.Late + " 分钟" : "0")}，早退 {(m.Early > 0 ? m.Early + " 分钟" : "0")}，缺勤 {(m.Absent > 0 ? m.Absent + " 分钟" : "0")}");
        TryText.Text = sb.ToString();
    }

    private static int OnMin(string hhmmss) =>
        hhmmss.Length >= 4 ? int.Parse(hhmmss[..2]) * 60 + int.Parse(hhmmss.Substring(2, 2)) : -1;

    private static string T(int minutes) => minutes < 0 ? "—" : $"{minutes / 60:00}:{minutes % 60:00}";

    /// <summary>「0755 1200 1202」或「07:55,12:00」都认。</summary>
    private static List<int> ParseTimes(string raw)
    {
        var list = new List<int>();
        foreach (var part in raw.Split(new[] { ' ', ',', '，', ';', '；', '\t', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var m = AttendanceService.ParseClock(part, -1);
            if (m >= 0 && m < 24 * 60) list.Add(m);
        }
        return list.Distinct().OrderBy(x => x).ToList();
    }

    // ---------- 套排班 ----------

    private async void Assign_Click(object sender, RoutedEventArgs e)
    {
        if (ShiftGrid.SelectedItem is not ShiftService.ShiftDef def)
        {
            PushStatus("先在左边选一个班次，再套排班");
            return;
        }
        var dept = (DeptCombo.SelectedItem as DeptItem)?.Id ?? "";
        if (dept == "")
        {
            PushStatus("先选部门");
            return;
        }

        var from = FromPicker.SelectedDate ?? DateTime.Today;
        var to = ToPicker.SelectedDate ?? from;
        if (from > to) (from, to) = (to, from);

        var ok = MessageBox.Show(this,
            $"把 {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd} 该部门在职员工的排班改成「{def.ClassId} {def.Name}」？\n\n" +
            "会先清掉这段区间里这些人的旧排班（timer_class_emp），旧客户端看到的排班也会跟着变。",
            "套用排班", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;

        try
        {
            AssignButton.IsEnabled = false;
            PushStatus("正在写排班…");
            var n = await ShiftService.AssignDeptAsync(Cs, from.ToString("yyyyMMdd"), to.ToString("yyyyMMdd"),
                dept, def.ClassId, CancellationToken.None);
            AssignText.Text = $"已套用：该部门 {from:MM-dd}~{to:MM-dd} 共 {n:N0} 行排班 = {def.ClassId} {def.Name}";
            PushStatus(AssignText.Text);
            Changed = true;
            _log?.Write($"[班次] 套排班 {dept} {from:yyyyMMdd}-{to:yyyyMMdd} → {def.ClassId}，{n} 行");
        }
        catch (Exception ex)
        {
            PushStatus("套排班失败：" + ex.Message);
            AssignText.Text = "套排班失败：" + ex.Message;
        }
        finally
        {
            AssignButton.IsEnabled = true;
        }
    }

    // ---------- 辅助分组 ----------

    private List<GroupShiftService.Rule> _groups = new();

    private async Task LoadGroupsAsync()
    {
        try
        {
            var keep = (GroupCombo.SelectedItem as GroupShiftService.Rule)?.GroupId;
            _groups = await GroupShiftService.LoadAsync(Cs, CancellationToken.None);
            GroupCombo.ItemsSource = _groups;
            GroupClassCombo.ItemsSource = _defs;
            if (_groups.Count == 0) return;
            GroupCombo.SelectedItem = _groups.FirstOrDefault(g => g.GroupId == keep) ?? _groups[0];
        }
        catch (Exception ex)
        {
            PushStatus("读辅助分组失败：" + ex.Message);
        }
    }

    private void GroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GroupCombo.SelectedItem is not GroupShiftService.Rule r) return;
        GroupDaysBox.Text = r.WorkDays;
        GroupClassCombo.SelectedItem = _defs.FirstOrDefault(d => d.ClassId == r.ClassId);
        GroupText.Text = $"{r.GroupText}：{r.Count:N0} 人在职，默认 {r.ClassText}，{r.DaysText}上班。";
    }

    private async void GroupSave_Click(object sender, RoutedEventArgs e)
    {
        if (GroupCombo.SelectedItem is not GroupShiftService.Rule r)
        {
            PushStatus("先选分组");
            return;
        }
        var cls = (GroupClassCombo.SelectedItem as ShiftService.ShiftDef)?.ClassId ?? "";
        try
        {
            GroupSaveButton.IsEnabled = false;
            var err = await GroupShiftService.SaveRuleAsync(Cs, r.GroupId, cls, GroupDaysBox.Text,
                CancellationToken.None);
            if (err != "")
            {
                PushStatus(err);
                return;
            }
            Changed = true;
            await LoadGroupsAsync();
            PushStatus($"分组 {r.GroupText} 的默认班次已保存：{(cls == "" ? "不指定" : cls)}，工作日 {GroupDaysBox.Text}");
            _log?.Write($"[班次] 分组默认 {r.GroupId} → {cls} / {GroupDaysBox.Text}");
        }
        catch (Exception ex)
        {
            PushStatus("保存分组默认失败：" + ex.Message);
        }
        finally
        {
            GroupSaveButton.IsEnabled = true;
        }
    }

    private async void GroupAssign_Click(object sender, RoutedEventArgs e)
    {
        if (GroupCombo.SelectedItem is not GroupShiftService.Rule r)
        {
            PushStatus("先选分组");
            return;
        }
        var cls = (GroupClassCombo.SelectedItem as ShiftService.ShiftDef)?.ClassId ?? "";
        if (cls == "")
        {
            PushStatus("先给这个分组选一个默认班次");
            return;
        }
        var from = FromPicker.SelectedDate ?? DateTime.Today;
        var to = ToPicker.SelectedDate ?? from;
        if (from > to) (from, to) = (to, from);
        var days = GroupDaysBox.Text.Trim();

        var ok = MessageBox.Show(this,
            $"把 {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd} 里 {r.GroupText}（{r.Count:N0} 人）" +
            $"在「{GroupShiftService.DaysTextOf(days)}」的排班都写成「{cls}」，其余日子不动？\n\n" +
            "个人单独指定的排班会被这天的组排班覆盖（要保留就之后再用「套用到该人」改回来）。",
            "按分组套排班", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;

        try
        {
            GroupAssignButton.IsEnabled = false;
            PushStatus("正在按分组写排班…");
            var n = await GroupShiftService.AssignGroupAsync(Cs, from, to, r.GroupId, cls, days,
                CancellationToken.None);
            var msg = $"已套用：{r.GroupText} {from:MM-dd}~{to:MM-dd} 共 {n:N0} 行排班 = {cls}（{GroupShiftService.DaysTextOf(days)}）";
            GroupText.Text = msg;
            PushStatus(msg);
            Changed = true;
            _log?.Write($"[班次] 分组套排班 {r.GroupId} {from:yyyyMMdd}-{to:yyyyMMdd} → {cls}，{n} 行");
        }
        catch (Exception ex)
        {
            PushStatus("按分组套排班失败：" + ex.Message);
            GroupText.Text = "失败：" + ex.Message;
        }
        finally
        {
            GroupAssignButton.IsEnabled = true;
        }
    }

    private async void EmpAssign_Click(object sender, RoutedEventArgs e)
    {
        var emp = EmpBox.Text.Trim();
        var cls = (GroupClassCombo.SelectedItem as ShiftService.ShiftDef)?.ClassId
                  ?? (ShiftGrid.SelectedItem as ShiftService.ShiftDef)?.ClassId ?? "";
        if (emp == "")
        {
            PushStatus("填一下工号");
            return;
        }
        if (cls == "")
        {
            PushStatus("先选一个班次（分组默认班次或左边列表里选的）");
            return;
        }
        var from = FromPicker.SelectedDate ?? DateTime.Today;
        var to = ToPicker.SelectedDate ?? from;
        if (from > to) (from, to) = (to, from);
        try
        {
            EmpAssignButton.IsEnabled = false;
            var n = await GroupShiftService.AssignEmpAsync(Cs, from, to, emp, cls, CancellationToken.None);
            var msg = $"已把 {emp} 在 {from:MM-dd}~{to:MM-dd} 的排班指定为 {cls}（{n} 行）";
            GroupText.Text = msg;
            PushStatus(msg);
            Changed = true;
            _log?.Write($"[班次] 单人排班 {emp} {from:yyyyMMdd}-{to:yyyyMMdd} → {cls}");
        }
        catch (Exception ex)
        {
            PushStatus("单人排班失败：" + ex.Message);
        }
        finally
        {
            EmpAssignButton.IsEnabled = true;
        }
    }

    // ---------- 其他 ----------

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        _current = null;
        await InitAsync();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void PushStatus(string text) => StatusText.Text = $"{DateTime.Now:HH:mm:ss} {text}";
}
