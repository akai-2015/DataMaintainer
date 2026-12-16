using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

/// <summary>
/// 加班单服务：各部门文员在网页上写单，主管/管理员审核。
/// 建三张自己名下的表（dm_ot_user / dm_ot_form / dm_ot_item），不碰 HR 的任何表。
/// </summary>
public static class OvertimeService
{
    public sealed class OtUser
    {
        public int Id { get; init; }
        public string Login { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string DeptId { get; init; } = "";
        public string DeptName { get; init; } = "";
        public string Role { get; init; } = "clerk";
        public bool Active { get; init; }

        /// <summary>管理员 / 主管能看全部并审核。</summary>
        public bool CanReview => Role is "admin" or "manager";
        public bool IsAdmin => Role == "admin";
    }

    public sealed class FormRow
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string DeptId { get; set; } = "";
        public string DeptName { get; set; } = "";
        public string Applicant { get; set; } = "";
        public string OtDate { get; set; } = "";
        public string StartTime { get; set; } = "";
        public string EndTime { get; set; } = "";
        public double Hours { get; set; }
        /// <summary>workday / restday / holiday</summary>
        public string OtType { get; set; } = "workday";
        /// <summary>餐补金额（0 = 不申请）</summary>
        public double Meal { get; set; }
        public string Reason { get; set; } = "";
        public string Status { get; set; } = "";
        public string CreatedBy { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string ReviewedBy { get; set; } = "";
        public string ReviewNote { get; set; } = "";
        public List<ItemRow> Items { get; set; } = new();
    }

    public sealed class ItemRow
    {
        public string EmpId { get; set; } = "";
        public string EmpName { get; set; } = "";
        public double Hours { get; set; }
        public string Note { get; set; } = "";
    }

    public static string StatusText(string s) => s switch
    {
        "draft" => "草稿",
        "submitted" => "待审核",
        "approved" => "已通过",
        "rejected" => "已驳回",
        _ => s
    };

    // ---------- 建表 ----------

    public static async Task EnsureSchemaAsync(string cs, CancellationToken ct)
    {
        const string sql = """
            if object_id('dm_ot_user') is null
            create table dm_ot_user(
              id int identity(1,1) primary key,
              login varchar(50) not null,
              pwd_hash varchar(200) not null,
              salt varchar(64) not null,
              display_name nvarchar(50) not null default '',
              dept_id varchar(20) not null default '',
              dept_name nvarchar(60) not null default '',
              role varchar(20) not null default 'clerk',
              active bit not null default 1,
              created_at datetime not null default getdate()
            );
            if not exists (select 1 from sys.indexes where name='ux_dm_ot_user_login')
            create unique index ux_dm_ot_user_login on dm_ot_user(login);

            if object_id('dm_ot_form') is null
            create table dm_ot_form(
              id int identity(1,1) primary key,
              code varchar(30) not null default '',
              dept_id varchar(20) not null default '',
              dept_name nvarchar(60) not null default '',
              applicant nvarchar(50) not null default '',
              ot_date char(8) not null default '',
              start_time char(5) not null default '',
              end_time char(5) not null default '',
              hours decimal(6,2) not null default 0,
              reason nvarchar(500) not null default '',
              status varchar(12) not null default 'draft',
              created_by varchar(50) not null default '',
              created_at datetime not null default getdate(),
              submitted_at datetime null,
              reviewed_by varchar(50) not null default '',
              reviewed_at datetime null,
              review_note nvarchar(300) not null default ''
            );
            if object_id('dm_ot_item') is null
            create table dm_ot_item(
              id int identity(1,1) primary key,
              form_id int not null,
              emp_id varchar(20) not null default '',
              emp_name nvarchar(50) not null default '',
              hours decimal(6,2) not null default 0,
              note nvarchar(200) not null default ''
            );
            if not exists (select 1 from sys.indexes where name='ix_dm_ot_item_form')
            create index ix_dm_ot_item_form on dm_ot_item(form_id);

            -- 2.0 补字段：加班类型（workday 工作日 / restday 休息日 / holiday 节假日）、餐补金额
            if col_length('dm_ot_form','ot_type') is null
            alter table dm_ot_form add ot_type varchar(12) not null default 'workday';
            if col_length('dm_ot_form','meal') is null
            alter table dm_ot_form add meal decimal(8,2) not null default 0;
            """;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync(ct);

        // 没有任何账号就种一个管理员：admin / admin123，第一次登录后请改
        await using var chk = new SqlCommand("select count(*) from dm_ot_user", conn);
        var n = Convert.ToInt32(await chk.ExecuteScalarAsync(ct));
        if (n == 0)
        {
            var (hash, salt) = Hash("admin123");
            await using var ins = new SqlCommand(
                "insert into dm_ot_user(login,pwd_hash,salt,display_name,role) values('admin',@h,@s,N'系统管理员','admin')", conn);
            ins.Parameters.AddWithValue("@h", hash);
            ins.Parameters.AddWithValue("@s", salt);
            await ins.ExecuteNonQueryAsync(ct);
        }
    }

    // ---------- 口令 ----------

    private static (string Hash, string Salt) Hash(string pwd, string? salt = null)
    {
        var saltBytes = salt is null
            ? RandomNumberGenerator.GetBytes(16)
            : Convert.FromBase64String(salt);
        var key = Rfc2898DeriveBytes.Pbkdf2(pwd, saltBytes, 12000, HashAlgorithmName.SHA256, 32);
        return (Convert.ToBase64String(key), Convert.ToBase64String(saltBytes));
    }

    // ---------- 账号 ----------

    public static async Task<OtUser?> LoginAsync(string cs, string login, string pwd, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select top 1 id, login, pwd_hash, salt, display_name, dept_id, dept_name, role, active from dm_ot_user where login=@l", conn);
        cmd.Parameters.AddWithValue("@l", login.Trim());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;

        var hash = r.GetString(2);
        var salt = r.GetString(3);
        var calc = Hash(pwd, salt).Hash;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(calc), Encoding.UTF8.GetBytes(hash)))
            return null;

        return new OtUser
        {
            Id = r.GetInt32(0),
            Login = r.GetString(1).Trim(),
            DisplayName = r.IsDBNull(4) ? "" : r.GetString(4),
            DeptId = r.IsDBNull(5) ? "" : r.GetString(5).Trim(),
            DeptName = r.IsDBNull(6) ? "" : r.GetString(6),
            Role = r.IsDBNull(7) ? "clerk" : r.GetString(7).Trim(),
            Active = !r.IsDBNull(8) && r.GetBoolean(8)
        };
    }

    public static async Task<List<OtUser>> UsersAsync(string cs, CancellationToken ct)
    {
        var list = new List<OtUser>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select id, login, display_name, dept_id, dept_name, role, active from dm_ot_user order by id", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new OtUser
            {
                Id = r.GetInt32(0),
                Login = r.GetString(1).Trim(),
                DisplayName = r.IsDBNull(2) ? "" : r.GetString(2),
                DeptId = r.IsDBNull(3) ? "" : r.GetString(3).Trim(),
                DeptName = r.IsDBNull(4) ? "" : r.GetString(4),
                Role = r.IsDBNull(5) ? "clerk" : r.GetString(5).Trim(),
                Active = !r.IsDBNull(6) && r.GetBoolean(6)
            });
        return list;
    }

    /// <summary>新建或改账号（只允许管理员）。密码为空表示不改。</summary>
    public static async Task<string> SaveUserAsync(
        string cs, int id, string login, string pwd, string displayName, string deptId, string deptName,
        string role, bool active, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        if (id <= 0)
        {
            await using var exists = new SqlCommand("select count(*) from dm_ot_user where login=@l", conn);
            exists.Parameters.AddWithValue("@l", login.Trim());
            if (Convert.ToInt32(await exists.ExecuteScalarAsync(ct)) > 0) return "登录名已存在";

            var (hash, salt) = Hash(string.IsNullOrWhiteSpace(pwd) ? "123456" : pwd);
            await using var ins = new SqlCommand(
                "insert into dm_ot_user(login,pwd_hash,salt,display_name,dept_id,dept_name,role,active) " +
                "values(@l,@h,@s,@d,@di,@dn,@r,@a)", conn);
            ins.Parameters.AddWithValue("@l", login.Trim());
            ins.Parameters.AddWithValue("@h", hash);
            ins.Parameters.AddWithValue("@s", salt);
            ins.Parameters.AddWithValue("@d", displayName);
            ins.Parameters.AddWithValue("@di", deptId);
            ins.Parameters.AddWithValue("@dn", deptName);
            ins.Parameters.AddWithValue("@r", role);
            ins.Parameters.AddWithValue("@a", active);
            await ins.ExecuteNonQueryAsync(ct);
            return "";
        }

        var set = "display_name=@d, dept_id=@di, dept_name=@dn, role=@r, active=@a";
        if (!string.IsNullOrWhiteSpace(pwd))
        {
            var (hash, salt) = Hash(pwd);
            set += ", pwd_hash=@h, salt=@s";
        }
        await using var upd = new SqlCommand($"update dm_ot_user set {set} where id=@id", conn);
        upd.Parameters.AddWithValue("@id", id);
        upd.Parameters.AddWithValue("@d", displayName);
        upd.Parameters.AddWithValue("@di", deptId);
        upd.Parameters.AddWithValue("@dn", deptName);
        upd.Parameters.AddWithValue("@r", role);
        upd.Parameters.AddWithValue("@a", active);
        if (!string.IsNullOrWhiteSpace(pwd))
        {
            var (hash, salt) = Hash(pwd);
            upd.Parameters.AddWithValue("@h", hash);
            upd.Parameters.AddWithValue("@s", salt);
        }
        await upd.ExecuteNonQueryAsync(ct);
        return "";
    }

    // ---------- 员工 / 部门 ----------

    public static async Task<List<(string DeptId, string DeptName)>> DeptsAsync(string cs, CancellationToken ct)
    {
        var list = new List<(string, string)>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select dept_id, max(dept_name) from emp_dept group by dept_id order by max(dept_name)", conn)
        { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add((r.IsDBNull(0) ? "" : r.GetString(0).Trim(), r.IsDBNull(1) ? "" : r.GetString(1)));
        return list;
    }

    public static async Task<List<(string EmpId, string Name, string Dept)>> EmployeesAsync(
        string cs, string? deptId, CancellationToken ct)
    {
        var list = new List<(string, string, string)>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        var sql = "select top 2000 e.emp_id, e.name, isnull(d.dept_name, isnull(e.dept_id,'')) " +
                  "from emp e left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d " +
                  "on d.dept_id = e.dept_id " +
                  (string.IsNullOrWhiteSpace(deptId) ? "" : "where e.dept_id = @d ") +
                  "order by d.dept_name, e.emp_id";
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        if (!string.IsNullOrWhiteSpace(deptId)) cmd.Parameters.AddWithValue("@d", deptId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add((
                r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? "" : r.GetString(2)));
        return list;
    }

    // ---------- 单据 ----------

    public static async Task<List<FormRow>> FormsAsync(
        string cs, OtUser user, string? status, CancellationToken ct, int take = 200)
    {
        var where = new List<string>();
        if (!user.CanReview) where.Add("created_by = @me");
        if (!string.IsNullOrWhiteSpace(status) && status != "all") where.Add("status = @st");
        var sql = "select top " + take +
                  " id, code, dept_id, dept_name, applicant, ot_date, start_time, end_time, hours, reason, status," +
                  " created_by, created_at, reviewed_by, review_note, ot_type, meal" +
                  " from dm_ot_form" +
                  (where.Count > 0 ? " where " + string.Join(" and ", where) : "") +
                  " order by id desc";

        var list = new List<FormRow>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        if (where.Contains("created_by = @me")) cmd.Parameters.AddWithValue("@me", user.Login);
        if (where.Contains("status = @st")) cmd.Parameters.AddWithValue("@st", status);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(ReadForm(r));
        await r.CloseAsync();

        if (list.Count == 0) return list;
        var ids = string.Join(",", list.Select(x => x.Id));
        await using var icmd = new SqlCommand(
            $"select form_id, emp_id, emp_name, hours, note from dm_ot_item where form_id in ({ids}) order by id", conn);
        await using var ir = await icmd.ExecuteReaderAsync(ct);
        var map = list.ToDictionary(x => x.Id);
        while (await ir.ReadAsync(ct))
        {
            var fid = ir.GetInt32(0);
            if (!map.TryGetValue(fid, out var form)) continue;
            form.Items.Add(new ItemRow
            {
                EmpId = ir.IsDBNull(1) ? "" : ir.GetString(1).Trim(),
                EmpName = ir.IsDBNull(2) ? "" : ir.GetString(2),
                Hours = ir.IsDBNull(3) ? 0 : Convert.ToDouble(ir.GetValue(3)),
                Note = ir.IsDBNull(4) ? "" : ir.GetString(4)
            });
        }
        return list;
    }

    private static FormRow ReadForm(SqlDataReader r) => new()
    {
        Id = r.GetInt32(0),
        Code = r.IsDBNull(1) ? "" : r.GetString(1).Trim(),
        DeptId = r.IsDBNull(2) ? "" : r.GetString(2).Trim(),
        DeptName = r.IsDBNull(3) ? "" : r.GetString(3),
        Applicant = r.IsDBNull(4) ? "" : r.GetString(4),
        OtDate = r.IsDBNull(5) ? "" : r.GetString(5).Trim(),
        StartTime = r.IsDBNull(6) ? "" : r.GetString(6).Trim(),
        EndTime = r.IsDBNull(7) ? "" : r.GetString(7).Trim(),
        Hours = r.IsDBNull(8) ? 0 : Convert.ToDouble(r.GetValue(8)),
        Reason = r.IsDBNull(9) ? "" : r.GetString(9),
        Status = r.IsDBNull(10) ? "" : r.GetString(10).Trim(),
        CreatedBy = r.IsDBNull(11) ? "" : r.GetString(11).Trim(),
        CreatedAt = r.IsDBNull(12) ? DateTime.MinValue : r.GetDateTime(12),
        ReviewedBy = r.IsDBNull(13) ? "" : r.GetString(13),
        ReviewNote = r.IsDBNull(14) ? "" : r.GetString(14),
        OtType = r.IsDBNull(15) ? "workday" : r.GetString(15).Trim(),
        Meal = r.IsDBNull(16) ? 0 : Convert.ToDouble(r.GetValue(16))
    };

    public static string TypeText(string s) => s switch
    {
        "workday" => "工作日",
        "restday" => "休息日",
        "holiday" => "节假日",
        _ => s
    };

    /// <summary>存草稿（新建或改自己的草稿）。返回空串=成功，否则是错误说明。</summary>
    public static async Task<string> SaveFormAsync(
        string cs, OtUser user, int id, string deptId, string deptName, string applicant, string otDate,
        string startTime, string endTime, double hours, string otType, double meal, string reason,
        List<ItemRow> items, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(applicant)) return "申请人不能为空";
        if (otDate.Length != 8) return "加班日期不对";
        if (hours <= 0) return "加班时长要大于 0";
        if (otType is not ("workday" or "restday" or "holiday")) otType = "workday";
        if (meal < 0) meal = 0;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        if (id > 0)
        {
            await using var own = new SqlCommand(
                "select status, created_by from dm_ot_form where id=@id", conn);
            own.Parameters.AddWithValue("@id", id);
            await using var rr = await own.ExecuteReaderAsync(ct);
            if (!await rr.ReadAsync(ct)) return "单据不存在";
            var st = rr.IsDBNull(0) ? "" : rr.GetString(0).Trim();
            var by = rr.IsDBNull(1) ? "" : rr.GetString(1).Trim();
            await rr.CloseAsync();
            if (st != "draft") return "已提交的单子不能再改";
            if (!user.CanReview && !string.Equals(by, user.Login, StringComparison.OrdinalIgnoreCase))
                return "只能改自己写的单子";

            await using var upd = new SqlCommand(
                "update dm_ot_form set dept_id=@di, dept_name=@dn, applicant=@ap, ot_date=@d, start_time=@s, " +
                "end_time=@e, hours=@h, ot_type=@t, meal=@m, reason=@r where id=@id", conn);
            BindForm(upd, deptId, deptName, applicant, otDate, startTime, endTime, hours, otType, meal, reason);
            upd.Parameters.AddWithValue("@id", id);
            await upd.ExecuteNonQueryAsync(ct);

            await using var del = new SqlCommand("delete from dm_ot_item where form_id=@id", conn);
            del.Parameters.AddWithValue("@id", id);
            await del.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var ins = new SqlCommand(
                "insert into dm_ot_form(code,dept_id,dept_name,applicant,ot_date,start_time,end_time,hours,ot_type,meal,reason,status,created_by) " +
                "output inserted.id values(@code,@di,@dn,@ap,@d,@s,@e,@h,@t,@m,@r,'draft',@by)", conn);
            BindForm(ins, deptId, deptName, applicant, otDate, startTime, endTime, hours, otType, meal, reason);
            ins.Parameters.AddWithValue("@code", $"JB{DateTime.Now:yyyyMMddHHmmss}");
            ins.Parameters.AddWithValue("@by", user.Login);
            id = Convert.ToInt32(await ins.ExecuteScalarAsync(ct));
        }

        foreach (var it in items.Where(x => !string.IsNullOrWhiteSpace(x.EmpId)))
        {
            await using var ii = new SqlCommand(
                "insert into dm_ot_item(form_id,emp_id,emp_name,hours,note) values(@f,@e,@n,@h,@m)", conn);
            ii.Parameters.AddWithValue("@f", id);
            ii.Parameters.AddWithValue("@e", it.EmpId);
            ii.Parameters.AddWithValue("@n", it.EmpName);
            ii.Parameters.AddWithValue("@h", it.Hours <= 0 ? hours : it.Hours);
            ii.Parameters.AddWithValue("@m", it.Note);
            await ii.ExecuteNonQueryAsync(ct);
        }
        return "";
    }

    private static void BindForm(SqlCommand cmd, string deptId, string deptName, string applicant,
        string otDate, string startTime, string endTime, double hours, string otType, double meal, string reason)
    {
        cmd.Parameters.AddWithValue("@di", deptId);
        cmd.Parameters.AddWithValue("@dn", deptName);
        cmd.Parameters.AddWithValue("@ap", applicant);
        cmd.Parameters.AddWithValue("@d", otDate);
        cmd.Parameters.AddWithValue("@s", startTime);
        cmd.Parameters.AddWithValue("@e", endTime);
        cmd.Parameters.AddWithValue("@h", (decimal)Math.Round(hours, 2));
        cmd.Parameters.AddWithValue("@t", otType);
        cmd.Parameters.AddWithValue("@m", (decimal)Math.Round(meal, 2));
        cmd.Parameters.AddWithValue("@r", reason);
    }

    public static async Task<string> SetStatusAsync(
        string cs, OtUser user, int id, string action, string note, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var own = new SqlCommand("select status, created_by from dm_ot_form where id=@id", conn);
        own.Parameters.AddWithValue("@id", id);
        await using var rr = await own.ExecuteReaderAsync(ct);
        if (!await rr.ReadAsync(ct)) return "单据不存在";
        var st = rr.IsDBNull(0) ? "" : rr.GetString(0).Trim();
        var by = rr.IsDBNull(1) ? "" : rr.GetString(1).Trim();
        await rr.CloseAsync();

        switch (action)
        {
            case "submit":
                if (st != "draft") return "只有草稿能提交";
                if (!string.Equals(by, user.Login, StringComparison.OrdinalIgnoreCase) && !user.CanReview)
                    return "只能提交自己的单子";
                await using (var c = new SqlCommand(
                    "update dm_ot_form set status='submitted', submitted_at=getdate(), code=case when code='' then @code else code end where id=@id", conn))
                {
                    c.Parameters.AddWithValue("@id", id);
                    c.Parameters.AddWithValue("@code", $"JB{DateTime.Now:yyyyMMddHHmmss}");
                    await c.ExecuteNonQueryAsync(ct);
                }
                return "";

            case "approve":
            case "reject":
                if (!user.CanReview) return "没有审核权限";
                if (st != "submitted") return "只有待审核的单子能审";
                await using (var c = new SqlCommand(
                    "update dm_ot_form set status=@st, reviewed_by=@by, reviewed_at=getdate(), review_note=@n where id=@id", conn))
                {
                    c.Parameters.AddWithValue("@id", id);
                    c.Parameters.AddWithValue("@st", action == "approve" ? "approved" : "rejected");
                    c.Parameters.AddWithValue("@by", user.DisplayName == "" ? user.Login : user.DisplayName);
                    c.Parameters.AddWithValue("@n", note);
                    await c.ExecuteNonQueryAsync(ct);
                }
                return "";

            case "delete":
                if (st != "draft" && !user.IsAdmin) return "只有草稿能删（管理员除外）";
                if (!user.CanReview && !string.Equals(by, user.Login, StringComparison.OrdinalIgnoreCase))
                    return "只能删自己的单子";
                await using (var c = new SqlCommand("delete from dm_ot_item where form_id=@id; delete from dm_ot_form where id=@id", conn))
                {
                    c.Parameters.AddWithValue("@id", id);
                    await c.ExecuteNonQueryAsync(ct);
                }
                return "";

            default:
                return "不认识的动作";
        }
    }

    /// <summary>单张加班单导出 CSV（给财务/HR 存档）。</summary>
    public static async Task<string> CsvAsync(string cs, int id, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select code, dept_name, applicant, ot_date, start_time, end_time, hours, reason, status, created_by, created_at, " +
            "reviewed_by, review_note, ot_type, meal from dm_ot_form where id=@id", conn);
        cmd.Parameters.AddWithValue("@id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return "";

        var sb = new StringBuilder();
        sb.AppendLine("加班单号," + Csv(r.IsDBNull(0) ? "" : r.GetString(0)));
        sb.AppendLine("部门," + Csv(r.IsDBNull(1) ? "" : r.GetString(1)));
        sb.AppendLine("申请人," + Csv(r.IsDBNull(2) ? "" : r.GetString(2)));
        sb.AppendLine("加班日期," + Csv(r.IsDBNull(3) ? "" : r.GetString(3)));
        sb.AppendLine("起止," + Csv((r.IsDBNull(4) ? "" : r.GetString(4)) + "-" + (r.IsDBNull(5) ? "" : r.GetString(5))));
        sb.AppendLine("时长(小时)," + (r.IsDBNull(6) ? "0" : Convert.ToString(r.GetValue(6))));
        sb.AppendLine("加班类型," + TypeText(r.IsDBNull(13) ? "workday" : r.GetString(13).Trim()));
        sb.AppendLine("餐补(元)," + (r.IsDBNull(14) ? "0" : Convert.ToString(r.GetValue(14))));
        sb.AppendLine("事由," + Csv(r.IsDBNull(7) ? "" : r.GetString(7)));
        sb.AppendLine("状态," + StatusText(r.IsDBNull(8) ? "" : r.GetString(8).Trim()));
        sb.AppendLine("填报人," + Csv(r.IsDBNull(9) ? "" : r.GetString(9)));
        sb.AppendLine("审核人," + Csv(r.IsDBNull(11) ? "" : r.GetString(11)));
        sb.AppendLine("审核备注," + Csv(r.IsDBNull(12) ? "" : r.GetString(12)));
        sb.AppendLine();
        sb.AppendLine("工号,姓名,时长(小时),备注");
        await r.CloseAsync();

        await using var icmd = new SqlCommand(
            "select emp_id, emp_name, hours, note from dm_ot_item where form_id=@id order by id", conn);
        icmd.Parameters.AddWithValue("@id", id);
        await using var ir = await icmd.ExecuteReaderAsync(ct);
        while (await ir.ReadAsync(ct))
            sb.AppendLine(string.Join(",",
                Csv(ir.IsDBNull(0) ? "" : ir.GetString(0).Trim()),
                Csv(ir.IsDBNull(1) ? "" : ir.GetString(1)),
                ir.IsDBNull(2) ? "0" : Convert.ToString(ir.GetValue(2)),
                Csv(ir.IsDBNull(3) ? "" : ir.GetString(3))));

        return sb.ToString();
    }

    private static string Csv(string s) =>
        s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
