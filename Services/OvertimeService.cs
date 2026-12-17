using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace DataMaintainer.Services;

/// <summary>
/// 加班单服务。2026-12 起按厂里老 HR（timer_overtime）的口径重做：
/// **一人一行**，字段是「工号 / 部门 / 加班日期 / 开始时间 / 小时 / 类型 A·B·C / 倍数 / 备注 / 审批人 / 状态」，
/// 不再有「一张单 + 一堆明细」两层。老系统那套没有结束时间、没有写死倍率、也没有单号，这里照它来。
/// 表：dm_ot（加班行）、dm_ot_type（加班类型字典）、dm_ot_user（网页账号）。HR 自己的表一张都不碰。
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

    /// <summary>一条加班记录 = 一个人某天某段时间的加班（对应旧库 timer_overtime 一行）。</summary>
    public sealed class OtRow
    {
        public int Id { get; set; }
        public string EmpId { get; set; } = "";
        public string EmpName { get; set; } = "";
        public string DeptId { get; set; } = "";
        public string DeptName { get; set; } = "";
        /// <summary>加班日期 yyyymmdd</summary>
        public string OtDate { get; set; } = "";
        /// <summary>开始时间 hhmmss（旧库同格式，180000 = 18:00）</summary>
        public string BegTime { get; set; } = "";
        /// <summary>加班小时数（旧库就存小时，不靠起止相减）</summary>
        public double Hours { get; set; }
        /// <summary>加班类型 A / B / C，可多选逗号分隔（旧库存过 "C,B"）</summary>
        public string OtType { get; set; } = "A";
        /// <summary>折算倍数（旧库行上单独存 factor，不按类型写死）</summary>
        public double Factor { get; set; } = 1;
        public string Note { get; set; } = "";
        /// <summary>审批人（旧库 agree_emp_id）</summary>
        public string ApproveEmp { get; set; } = "";
        public string Status { get; set; } = "draft";
        public string CreatedBy { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string ReviewedBy { get; set; } = "";
        public string ReviewNote { get; set; } = "";
        public DateTime? SubmittedAt { get; set; }
        /// <summary>到点没人审就自动通过的时刻（提交时算好，提交后第 N 天 12:00）。</summary>
        public DateTime? AutoApproveAt { get; set; }
        /// <summary>管理员反审核过：这条不再自动通过，必须人工再审。</summary>
        public bool AutoHold { get; set; }
    }

    public sealed class OtTypeRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public double Factor { get; set; }
    }

    public static string StatusText(string s) => s switch
    {
        "draft" => "草稿",
        "submitted" => "待审核",
        "approved" => "已通过",
        "rejected" => "已驳回",
        _ => s
    };

    /// <summary>旧库 benefit_state 的写法：B = 已确认。导出/回填时用。</summary>
    public static string LegacyState(string status) => status switch
    {
        "approved" => "B",
        "rejected" => "R",
        _ => ""
    };

    // ---------- 建表 / 迁移 ----------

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

            -- 加班类型字典：A 业务紧张 / B 平时加班 / C 周末加班（老系统的三个）
            if object_id('dm_ot_type') is null
            create table dm_ot_type(
              overtime_type_id varchar(4) not null primary key,
              name nvarchar(30) not null default '',
              factor decimal(5,2) not null default 1,
              sort_no int not null default 0
            );
            if not exists (select 1 from dm_ot_type)
            insert into dm_ot_type(overtime_type_id,name,factor,sort_no) values
              ('A',N'业务紧张',1.00,1),
              ('B',N'平时加班',1.50,2),
              ('C',N'周末加班',2.00,3);

            -- 一人一行，照 timer_overtime 的字段
            if object_id('dm_ot') is null
            create table dm_ot(
              id int identity(1,1) primary key,
              emp_id varchar(20) not null default '',
              emp_name nvarchar(50) not null default '',
              dept_id varchar(20) not null default '',
              dept_name nvarchar(60) not null default '',
              ot_date char(8) not null default '',
              beg_time char(6) not null default '',
              hours decimal(6,2) not null default 0,
              ot_type varchar(16) not null default 'A',
              factor decimal(5,2) not null default 1,
              rest_minutes decimal(6,2) not null default 0,
              benefit_fee decimal(8,2) not null default 0,
              note nvarchar(240) not null default '',
              approve_emp varchar(50) not null default '',
              status varchar(12) not null default 'draft',
              src_code varchar(40) not null default '',
              created_by varchar(50) not null default '',
              created_at datetime not null default getdate(),
              submitted_at datetime null,
              reviewed_by varchar(50) not null default '',
              reviewed_at datetime null,
              review_note nvarchar(300) not null default ''
            );
            if not exists (select 1 from sys.indexes where name='ix_dm_ot_emp_day')
            create index ix_dm_ot_emp_day on dm_ot(emp_id, ot_date);
            if not exists (select 1 from sys.indexes where name='ix_dm_ot_status')
            create index ix_dm_ot_status on dm_ot(status);
            -- 2.4.0：自动审核到点时间 + 反审核后不再被自动通过
            if col_length('dm_ot','auto_approve_at') is null
              alter table dm_ot add auto_approve_at datetime null;
            if col_length('dm_ot','auto_hold') is null
              alter table dm_ot add auto_hold bit not null default 0;
            """;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync(ct);

        await MigrateOldFormsAsync(conn, ct);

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

    /// <summary>
    /// 2.2.x 的「申请单 + 明细」老结构 → 一人一行。
    /// 只在 dm_ot 还是空的时候跑一次；原来的 dm_ot_form / dm_ot_item 不删，留着能对账。
    /// </summary>
    private static async Task MigrateOldFormsAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var chk = new SqlCommand(
            "select case when object_id('dm_ot_form') is null then 0 else 1 end, " +
            "case when object_id('dm_ot_item') is null then 0 else 1 end, (select count(*) from dm_ot)", conn);
        await using var r = await chk.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return;
        var hasForm = r.GetInt32(0) == 1;
        var hasItem = r.GetInt32(1) == 1;
        var n = r.GetInt32(2);
        await r.CloseAsync();
        if (!hasForm || !hasItem || n > 0) return;

        const string sql = """
            insert into dm_ot(emp_id,emp_name,dept_id,dept_name,ot_date,beg_time,hours,ot_type,factor,note,
                              approve_emp,status,src_code,created_by,created_at,submitted_at,reviewed_by,reviewed_at,review_note)
            select i.emp_id, i.emp_name, f.dept_id, f.dept_name, f.ot_date,
                   case when len(f.start_time)=5 then replace(f.start_time,':','')+'00'
                        when len(f.start_time)=8 then replace(f.start_time,':','')
                        else '' end,
                   case when i.hours>0 then i.hours else f.hours end,
                   case f.ot_type when 'restday' then 'C' when 'holiday' then 'A' else 'B' end,
                   case f.ot_type when 'restday' then 2.00 when 'holiday' then 3.00 else 1.50 end,
                   case when f.reason='' then i.note else f.reason end,
                   f.reviewed_by, f.status, f.code, f.created_by, f.created_at,
                   f.submitted_at, f.reviewed_by, f.reviewed_at, f.review_note
            from dm_ot_form f join dm_ot_item i on i.form_id=f.id
            where isnull(i.emp_id,'')<>'';
            """;
        await using var mig = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        await mig.ExecuteNonQueryAsync(ct);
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

        login = (login ?? "").Trim();
        if (login == "") return "登录账号不能为空";
        if (login.Length < 2 || login.Length > 20) return "登录账号 2~20 个字符";
        if (role is not ("admin" or "manager" or "clerk")) return "角色只能是 admin / manager / clerk";
        if (id <= 0)
        {
            if (!string.IsNullOrWhiteSpace(pwd) && pwd.Length < 6) return "密码至少 6 位";
            if (!string.IsNullOrWhiteSpace(pwd) && pwd.Length > 64) return "密码最长 64 位";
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
        if (!string.IsNullOrWhiteSpace(pwd) && (pwd.Length < 6 || pwd.Length > 64)) return "密码 6~64 位";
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

    /// <summary>服务器端改密码：只要登录名 + 新密码，不要求旧密码。返回空串=成功。</summary>
    public static async Task<string> SetPasswordAsync(string cs, string login, string pwd, CancellationToken ct)
    {
        login = (login ?? "").Trim();
        if (login == "") return "账号不能为空";
        if (string.IsNullOrWhiteSpace(pwd) || pwd.Length < 6) return "密码至少 6 位";
        if (pwd.Length > 64) return "密码最长 64 位";

        var (hash, salt) = Hash(pwd);
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var upd = new SqlCommand(
            "update dm_ot_user set pwd_hash=@h, salt=@s, active=1 where login=@l", conn);
        upd.Parameters.AddWithValue("@h", hash);
        upd.Parameters.AddWithValue("@s", salt);
        upd.Parameters.AddWithValue("@l", login);
        var n = await upd.ExecuteNonQueryAsync(ct);
        return n > 0 ? "" : $"没有账号「{login}」，先在网页的「账号」页开一个";
    }

    /// <summary>把 admin 重置成 admin123（账号不存在就建回来，并恢复启用）。返回空串=成功。</summary>
    public static async Task<string> ResetAdminAsync(string cs, CancellationToken ct)
    {
        var (hash, salt) = Hash("admin123");
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        await using var chk = new SqlCommand("select count(*) from dm_ot_user where login='admin'", conn);
        if (Convert.ToInt32(await chk.ExecuteScalarAsync(ct)) == 0)
        {
            await using var ins = new SqlCommand(
                "insert into dm_ot_user(login,pwd_hash,salt,display_name,role,active) " +
                "values('admin',@h,@s,N'系统管理员','admin',1)", conn);
            ins.Parameters.AddWithValue("@h", hash);
            ins.Parameters.AddWithValue("@s", salt);
            await ins.ExecuteNonQueryAsync(ct);
            return "";
        }

        await using var upd = new SqlCommand(
            "update dm_ot_user set pwd_hash=@h, salt=@s, active=1, role='admin' where login='admin'", conn);
        upd.Parameters.AddWithValue("@h", hash);
        upd.Parameters.AddWithValue("@s", salt);
        await upd.ExecuteNonQueryAsync(ct);
        return "";
    }


    /// <summary>本月总览，跟筛选条件/标签页无关（切到「待审核」数字也不该变）。</summary>
    public static async Task<(int Records, int People, int Pending, double ApprovedHours)> MonthStatsAsync(
        string cs, OtUser user, string? month, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(month) || month.Length != 6) month = DateTime.Today.ToString("yyyyMM");
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        var sql = "select count(*), count(distinct emp_id), " +
                  "isnull(sum(case when status='submitted' then 1 else 0 end),0), " +
                  "isnull(sum(case when status='approved' then hours else 0 end),0) " +
                  "from dm_ot where ot_date like @m + '%'";
        if (!user.CanReview) sql += " and created_by=@me";
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@m", month);
        if (!user.CanReview) cmd.Parameters.AddWithValue("@me", user.Login);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (0, 0, 0, 0);
        var rec = r.IsDBNull(0) ? 0 : r.GetInt32(0);
        var ppl = r.IsDBNull(1) ? 0 : r.GetInt32(1);
        var pend = r.IsDBNull(2) ? 0 : Convert.ToInt32(r.GetValue(2));
        var hrs = r.IsDBNull(3) ? 0 : Convert.ToDouble(r.GetValue(3));
        return (rec, ppl, pend, hrs);
    }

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

    public sealed class EmpBrief
    {
        public string EmpId { get; init; } = "";
        public string Name { get; init; } = "";
        public string DeptId { get; init; } = "";
        public string DeptName { get; init; } = "";
        /// <summary>emp.state：A 试用期 / B 合同期 / D 兼职 / F 已离职（老 HR 字典 emp_state）。</summary>
        public string State { get; init; } = "";
        public string StateText => State switch
        {
            "A" => "试用期",
            "B" => "合同期",
            "D" => "兼职",
            "F" => "已离职",
            _ => State
        };
    }

    /// <summary>
    /// 加班单能选的人：只给在职（老 HR 的 emp_state 里 A 试用期 / B 合同期 / D 兼职，F 才是离职）。
    /// 离职的人录进来既对不上工资，也会把老台账搞乱，所以在这里就挡掉。
    /// </summary>
    public static async Task<List<EmpBrief>> EmployeesAsync(
        string cs, string? deptId, string? keyword, CancellationToken ct)
    {
        var list = new List<EmpBrief>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        var sql = "select top 2000 e.emp_id, isnull(e.name,''), isnull(e.dept_id,''), " +
                  "isnull(d.dept_name, isnull(e.dept_id,'')), isnull(e.state,'') " +
                  "from emp e left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d " +
                  "on d.dept_id = e.dept_id " +
                  "where isnull(e.state,'') <> 'F' ";
        if (!string.IsNullOrWhiteSpace(deptId)) sql += "and e.dept_id = @d ";
        if (!string.IsNullOrWhiteSpace(keyword)) sql += "and (e.emp_id like @kw or e.name like @kw) ";
        sql += "order by d.dept_name, e.emp_id";
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        if (!string.IsNullOrWhiteSpace(deptId)) cmd.Parameters.AddWithValue("@d", deptId);
        if (!string.IsNullOrWhiteSpace(keyword)) cmd.Parameters.AddWithValue("@kw", "%" + keyword.Trim() + "%");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new EmpBrief
            {
                EmpId = r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                Name = r.IsDBNull(1) ? "" : r.GetString(1),
                DeptId = r.IsDBNull(2) ? "" : r.GetString(2).Trim(),
                DeptName = r.IsDBNull(3) ? "" : r.GetString(3),
                State = r.IsDBNull(4) ? "" : r.GetString(4).Trim()
            });
        return list;
    }

    /// <summary>各部门在职人数（批量录左边那排按部门挑人用）。</summary>
    public static async Task<List<(string DeptId, string DeptName, int Count)>> ActiveByDeptAsync(
        string cs, CancellationToken ct)
    {
        var list = new List<(string, string, int)>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select isnull(e.dept_id,''), isnull(d.dept_name, isnull(e.dept_id,'')), count(*) " +
            "from emp e left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d " +
            "on d.dept_id = e.dept_id " +
            "where isnull(e.state,'') <> 'F' group by e.dept_id, d.dept_name order by count(*) desc", conn)
        { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add((
                r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? 0 : r.GetInt32(2)));
        return list;
    }

    public static async Task<List<OtTypeRow>> TypesAsync(string cs, CancellationToken ct)
    {
        var list = new List<OtTypeRow>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "select overtime_type_id, name, factor from dm_ot_type order by sort_no, overtime_type_id", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new OtTypeRow
            {
                Id = r.IsDBNull(0) ? "" : r.GetString(0).Trim(),
                Name = r.IsDBNull(1) ? "" : r.GetString(1),
                Factor = r.IsDBNull(2) ? 1 : Convert.ToDouble(r.GetValue(2))
            });
        return list;
    }

    /// <summary>A/B/C → 显示名，多选（"C,B"）也能拼出来。</summary>
    public static string TypeText(string code, List<OtTypeRow>? types = null)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var parts = code.Split(new[] { ',', '/', '、' }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join("+", parts.Select(p =>
        {
            var t = types?.FirstOrDefault(x => string.Equals(x.Id, p.Trim(), StringComparison.OrdinalIgnoreCase));
            return t is null ? p.Trim() : t.Name;
        }));
    }

    // ---------- 加班行 ----------

    public static async Task<List<OtRow>> RowsAsync(
        string cs, OtUser user, string? status, string? fromDay, string? toDay, string? deptId, string? keyword,
        CancellationToken ct, int take = 500)
    {
        var where = new List<string>();
        fromDay = NormalizeDate(fromDay ?? "");
        toDay = NormalizeDate(toDay ?? "");
        if (!user.CanReview) where.Add("created_by = @me");
        if (!string.IsNullOrWhiteSpace(status) && status != "all") where.Add("status = @st");
        if (fromDay.Length == 8) where.Add("ot_date >= @fd");
        if (toDay.Length == 8) where.Add("ot_date <= @td");
        if (!string.IsNullOrWhiteSpace(deptId)) where.Add("dept_id = @dp");
        if (!string.IsNullOrWhiteSpace(keyword)) where.Add("(emp_id like @kw or emp_name like @kw or note like @kw)");

        var sql = "select top " + take +
                  " id, emp_id, emp_name, dept_id, dept_name, ot_date, beg_time, hours, ot_type, factor, note," +
                  " approve_emp, status, created_by, created_at, reviewed_by, review_note," +
                  " submitted_at, auto_approve_at, isnull(auto_hold,0)" +
                  " from dm_ot" +
                  (where.Count > 0 ? " where " + string.Join(" and ", where) : "") +
                  " order by ot_date desc, beg_time desc, id desc";

        var list = new List<OtRow>();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        if (where.Contains("created_by = @me")) cmd.Parameters.AddWithValue("@me", user.Login);
        if (where.Contains("status = @st")) cmd.Parameters.AddWithValue("@st", status);
        if (where.Contains("ot_date >= @fd")) cmd.Parameters.AddWithValue("@fd", fromDay);
        if (where.Contains("ot_date <= @td")) cmd.Parameters.AddWithValue("@td", toDay);
        if (where.Contains("dept_id = @dp")) cmd.Parameters.AddWithValue("@dp", deptId);
        if (where.Contains("(emp_id like @kw or emp_name like @kw or note like @kw)"))
            cmd.Parameters.AddWithValue("@kw", "%" + keyword!.Trim() + "%");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadRow(r));
        return list;
    }

    private static OtRow ReadRow(SqlDataReader r) => new()
    {
        Id = r.GetInt32(0),
        EmpId = r.IsDBNull(1) ? "" : r.GetString(1).Trim(),
        EmpName = r.IsDBNull(2) ? "" : r.GetString(2),
        DeptId = r.IsDBNull(3) ? "" : r.GetString(3).Trim(),
        DeptName = r.IsDBNull(4) ? "" : r.GetString(4),
        OtDate = r.IsDBNull(5) ? "" : r.GetString(5).Trim(),
        BegTime = r.IsDBNull(6) ? "" : r.GetString(6).Trim(),
        Hours = r.IsDBNull(7) ? 0 : Convert.ToDouble(r.GetValue(7)),
        OtType = r.IsDBNull(8) ? "" : r.GetString(8).Trim(),
        Factor = r.IsDBNull(9) ? 1 : Convert.ToDouble(r.GetValue(9)),
        Note = r.IsDBNull(10) ? "" : r.GetString(10),
        ApproveEmp = r.IsDBNull(11) ? "" : r.GetString(11).Trim(),
        Status = r.IsDBNull(12) ? "" : r.GetString(12).Trim(),
        CreatedBy = r.IsDBNull(13) ? "" : r.GetString(13).Trim(),
        CreatedAt = r.IsDBNull(14) ? DateTime.MinValue : r.GetDateTime(14),
        ReviewedBy = r.IsDBNull(15) ? "" : r.GetString(15),
        ReviewNote = r.IsDBNull(16) ? "" : r.GetString(16),
        SubmittedAt = r.IsDBNull(17) ? null : r.GetDateTime(17),
        AutoApproveAt = r.IsDBNull(18) ? null : r.GetDateTime(18),
        AutoHold = !r.IsDBNull(19) && r.GetBoolean(19)
    };

    /// <summary>把 "18:00" / "1800" / "180000" 统一成旧库的 hhmmss。</summary>
    public static string NormalizeTime(string t)
    {
        var s = (t ?? "").Trim().Replace(":", "").Replace("：", "");
        if (s.Length == 4) s += "00";
        if (s.Length != 6 || !s.All(char.IsDigit)) return "";
        var hh = int.Parse(s[..2]);
        var mm = int.Parse(s.Substring(2, 2));
        var ss = int.Parse(s.Substring(4, 2));
        if (hh > 23 || mm > 59 || ss > 59) return "";
        return s;
    }

    /// <summary>把 "2026-12-15" / "2026/12/15" / "20261215" 统一成旧库的 yyyymmdd。</summary>
    public static string NormalizeDate(string d)
    {
        var s = (d ?? "").Trim().Replace("-", "").Replace("/", "").Replace(".", "").Replace("年", "").Replace("月", "").Replace("日", "");
        return s.Length == 8 && s.All(char.IsDigit) ? s : "";
    }

    public static string PrettyTime(string legacy) =>
        legacy is { Length: >= 4 } ? legacy[..2] + ":" + legacy.Substring(2, 2) : legacy;

    /// <summary>新建或改一条（草稿才能改）。返回空串=成功。</summary>
    public static async Task<string> SaveRowAsync(
        string cs, OtUser user, int id, string empId, string empName, string deptId, string deptName,
        string otDate, string begTime, double hours, string otType, double factor, string note,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(empId)) return "请先选员工（工号不能为空）";
        otDate = NormalizeDate(otDate);
        if (otDate == "") return "加班日期不对";
        if (hours <= 0) return "加班时长要大于 0";
        if (hours > 24) return "一天加班不会超过 24 小时，请检查";
        var bt = NormalizeTime(begTime);
        if (bt == "") return "开始时间不对（例：18:00）";
        if (factor < 0 || factor > 5) return "倍数填 0~5 之间";
        otType = string.IsNullOrWhiteSpace(otType) ? "A" : otType.Trim().ToUpperInvariant();

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        // 工号必须是员工表里的人（老 HR 口径：加班单只认在职员工），姓名/部门一律按员工表回填
        var emp = await FindEmployeeAsync(conn, empId, ct);
        if (emp is null)
            return $"工号「{empId.Trim()}」不在员工表里，请从下拉候选里选；新员工先让 HR 建档";
        empId = emp.Value.EmpId;
        empName = emp.Value.Name;
        if (string.IsNullOrWhiteSpace(deptId)) deptId = emp.Value.DeptId;
        if (string.IsNullOrWhiteSpace(deptName) || deptName.Trim() == "（不指定）") deptName = emp.Value.DeptName;

        if (id > 0)
        {
            await using var own = new SqlCommand("select status, created_by from dm_ot where id=@id", conn);
            own.Parameters.AddWithValue("@id", id);
            await using var rr = await own.ExecuteReaderAsync(ct);
            if (!await rr.ReadAsync(ct)) return "这条记录不存在";
            var st = rr.IsDBNull(0) ? "" : rr.GetString(0).Trim();
            var by = rr.IsDBNull(1) ? "" : rr.GetString(1).Trim();
            await rr.CloseAsync();
            if (st != "draft") return "已提交的记录不能再改";
            if (!user.CanReview && !string.Equals(by, user.Login, StringComparison.OrdinalIgnoreCase))
                return "只能改自己填的";

            await using var upd = new SqlCommand(
                "update dm_ot set emp_id=@e, emp_name=@n, dept_id=@di, dept_name=@dn, ot_date=@d, beg_time=@b," +
                " hours=@h, ot_type=@t, factor=@f, note=@r where id=@id", conn);
            BindRow(upd, empId, empName, deptId, deptName, otDate, bt, hours, otType, factor, note);
            upd.Parameters.AddWithValue("@id", id);
            await upd.ExecuteNonQueryAsync(ct);
            return "";
        }

        // 同一人同一天同一开始时间只允许一条，免得重复录
        await using (var dup = new SqlCommand(
            "select count(*) from dm_ot where emp_id=@e and ot_date=@d and beg_time=@b", conn))
        {
            dup.Parameters.AddWithValue("@e", empId.Trim());
            dup.Parameters.AddWithValue("@d", otDate);
            dup.Parameters.AddWithValue("@b", bt);
            if (Convert.ToInt32(await dup.ExecuteScalarAsync(ct)) > 0)
                return $"{empName} {PrettyDate(otDate)} {PrettyTime(bt)} 已经有一条了";
        }

        await using var ins = new SqlCommand(
            "insert into dm_ot(emp_id,emp_name,dept_id,dept_name,ot_date,beg_time,hours,ot_type,factor,note,status,created_by)" +
            " values(@e,@n,@di,@dn,@d,@b,@h,@t,@f,@r,'draft',@by)", conn);
        BindRow(ins, empId, empName, deptId, deptName, otDate, bt, hours, otType, factor, note);
        ins.Parameters.AddWithValue("@by", user.Login);
        await ins.ExecuteNonQueryAsync(ct);
        return "";
    }

    /// <summary>批量录：一次给一天，多人多行。返回 (进库行数, 跳过说明, 新行 id)。</summary>
    public static async Task<(int Added, string Skipped, List<int> Ids)> SaveBatchAsync(
        string cs, OtUser user, string deptId, string deptName, string otDate, string begTime,
        string otType, double factor, double defaultHours, string note,
        List<(string EmpId, string EmpName, double Hours)> rows, CancellationToken ct)
    {
        var ids = new List<int>();
        otDate = NormalizeDate(otDate);
        if (otDate == "") return (0, "加班日期不对", ids);
        var bt = NormalizeTime(begTime);
        if (bt == "") return (0, "开始时间不对", ids);
        if (rows.Count == 0) return (0, "没有可录的人", ids);
        if (factor < 0 || factor > 5) return (0, "倍数填 0~5 之间", ids);

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);

        // 员工表：批量录同样只认在职员工，姓名/部门按表回填
        var known = await LoadEmployeeMapAsync(conn, ct);

        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var ex = new SqlCommand("select emp_id from dm_ot where ot_date=@d and beg_time=@b", conn))
        {
            ex.Parameters.AddWithValue("@d", otDate);
            ex.Parameters.AddWithValue("@b", bt);
            await using var rr = await ex.ExecuteReaderAsync(ct);
            while (await rr.ReadAsync(ct)) have.Add(rr.GetString(0).Trim());
        }

        var added = 0;
        var dup = 0;
        var unknown = new List<string>();
        foreach (var it in rows.Where(x => !string.IsNullOrWhiteSpace(x.EmpId)))
        {
            if (!known.TryGetValue(it.EmpId.Trim(), out var emp)) { unknown.Add(it.EmpId.Trim()); continue; }
            if (!have.Add(emp.EmpId)) { dup++; continue; }
            var hrs = it.Hours > 0 ? it.Hours : defaultHours;
            if (hrs <= 0) continue;
            if (hrs > 24) hrs = 24;
            var rowDeptId = string.IsNullOrWhiteSpace(deptId) ? emp.DeptId : deptId;
            var rowDeptName = string.IsNullOrWhiteSpace(deptName) || deptName.Trim() == "（不指定）"
                ? emp.DeptName : deptName;

            await using var ins = new SqlCommand(
                "insert into dm_ot(emp_id,emp_name,dept_id,dept_name,ot_date,beg_time,hours,ot_type,factor,note,status,created_by)" +
                " values(@e,@n,@di,@dn,@d,@b,@h,@t,@f,@r,'draft',@by); select cast(scope_identity() as int);", conn);
            BindRow(ins, emp.EmpId, emp.Name, rowDeptId, rowDeptName, otDate, bt, hrs, otType, factor, note);
            ins.Parameters.AddWithValue("@by", user.Login);
            ids.Add(Convert.ToInt32(await ins.ExecuteScalarAsync(ct)));
            added++;
        }

        var parts = new List<string>();
        if (dup > 0) parts.Add($"跳过 {dup} 人（同一天同一开始时间已有记录）");
        if (unknown.Count > 0)
            parts.Add($"跳过 {unknown.Count} 人「{string.Join("、", unknown.Take(5))}{(unknown.Count > 5 ? "…" : "")}」不在员工表里");
        return (added, string.Join("；", parts), ids);
    }

    /// <summary>员工表全量（工号大小写不敏感），批量录与校验共用。</summary>
    private static async Task<Dictionary<string, (string EmpId, string Name, string DeptId, string DeptName)>>
        LoadEmployeeMapAsync(SqlConnection conn, CancellationToken ct)
    {
        var map = new Dictionary<string, (string, string, string, string)>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqlCommand(
            "select e.emp_id, isnull(e.name,''), isnull(e.dept_id,''), isnull(d.dept_name, isnull(e.dept_id,'')) " +
            "from emp e left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d " +
            "on d.dept_id = e.dept_id", conn) { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
            if (id == "") continue;
            map[id] = (id,
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? "" : r.GetString(2).Trim(),
                r.IsDBNull(3) ? "" : r.GetString(3));
        }
        return map;
    }

    /// <summary>按工号找一个人；找不到返回 null。</summary>
    private static async Task<(string EmpId, string Name, string DeptId, string DeptName)?> FindEmployeeAsync(
        SqlConnection conn, string empId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(
            "select top 1 e.emp_id, isnull(e.name,''), isnull(e.dept_id,''), isnull(d.dept_name, isnull(e.dept_id,'')) " +
            "from emp e left join (select dept_id, max(dept_name) dept_name from emp_dept group by dept_id) d " +
            "on d.dept_id = e.dept_id where upper(e.emp_id) = upper(@e)", conn) { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@e", empId.Trim());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return (
            r.IsDBNull(0) ? empId.Trim() : r.GetString(0).Trim(),
            r.IsDBNull(1) ? "" : r.GetString(1),
            r.IsDBNull(2) ? "" : r.GetString(2).Trim(),
            r.IsDBNull(3) ? "" : r.GetString(3));
    }

    private static void BindRow(SqlCommand cmd, string empId, string empName, string deptId, string deptName,
        string otDate, string begTime, double hours, string otType, double factor, string note)
    {
        cmd.Parameters.AddWithValue("@e", empId.Trim());
        cmd.Parameters.AddWithValue("@n", empName ?? "");
        cmd.Parameters.AddWithValue("@di", deptId ?? "");
        cmd.Parameters.AddWithValue("@dn", deptName ?? "");
        cmd.Parameters.AddWithValue("@d", otDate);
        cmd.Parameters.AddWithValue("@b", begTime);
        cmd.Parameters.AddWithValue("@h", (decimal)Math.Round(hours, 2));
        cmd.Parameters.AddWithValue("@t", otType);
        cmd.Parameters.AddWithValue("@f", (decimal)Math.Round(factor, 2));
        cmd.Parameters.AddWithValue("@r", note ?? "");
    }

    public static string PrettyDate(string d) =>
        d is { Length: 8 } ? $"{d[..4]}-{d.Substring(4, 2)}-{d.Substring(6, 2)}" : d;

    /// <summary>勾选多条一起提交（批量录完 30 个人不用点 30 下）。返回提交了几条。</summary>
    public static async Task<int> SubmitManyAsync(
        string cs, OtUser user, IEnumerable<int> ids, CancellationToken ct, int autoDay = 3)
    {
        var list = ids.Distinct().Where(x => x > 0).Take(500).ToList();
        if (list.Count == 0) return 0;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "update dm_ot set status='submitted', submitted_at=getdate(), auto_hold=0, auto_approve_at=@aa " +
            "where status='draft' and id in (" + string.Join(",", list) + ")" +
            (user.CanReview ? "" : " and created_by=@me"), conn);
        cmd.Parameters.AddWithValue("@aa", (object?)AutoStamp(autoDay) ?? DBNull.Value);
        if (!user.CanReview) cmd.Parameters.AddWithValue("@me", user.Login);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>提交日算第 1 天，第 day 天的中午 12:00 还没审就自动通过；day ≤ 0 表示不自动通过。</summary>
    public static DateTime? AutoStamp(int day)
    {
        if (day <= 0) return null;
        var d = DateTime.Today.AddDays(day - 1).AddHours(12);
        return d;
    }

    /// <summary>
    /// 到点自动审核：提交满 N 天、12:00 已过、还没人审的，系统替主管通过。
    /// 管理员反审核过的（auto_hold=1）不再自动通过，必须人工再审。返回通过了几条。
    /// </summary>
    public static async Task<int> AutoApproveAsync(string cs, string note, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "update dm_ot set status='approved', approve_emp=N'系统自动', reviewed_by=N'系统自动', " +
            " reviewed_at=getdate(), " +
            " review_note=case when isnull(review_note,'')='' then @n else review_note + N'；' + @n end " +
            "where status='submitted' and isnull(auto_hold,0)=0 and auto_approve_at is not null " +
            " and auto_approve_at <= getdate()", conn) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@n", note);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>待审核情况：几条、最早几点自动通过（提醒条与页面倒计时用）。</summary>
    public static async Task<(int Pending, DateTime? FirstAuto, int Held)> PendingAsync(
        string cs, OtUser user, CancellationToken ct)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        var sql = "select count(*), min(case when isnull(auto_hold,0)=0 then auto_approve_at end), " +
                  "isnull(sum(case when isnull(auto_hold,0)=1 then 1 else 0 end),0) from dm_ot where status='submitted'";
        if (!user.CanReview) sql += " and created_by=@me";
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
        if (!user.CanReview) cmd.Parameters.AddWithValue("@me", user.Login);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (0, null, 0);
        return (
            r.IsDBNull(0) ? 0 : r.GetInt32(0),
            r.IsDBNull(1) ? null : r.GetDateTime(1),
            r.IsDBNull(2) ? 0 : Convert.ToInt32(r.GetValue(2)));
    }

    public static async Task<string> SetStatusAsync(
        string cs, OtUser user, int id, string action, string note, CancellationToken ct, int autoDay = 3)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await using var own = new SqlCommand("select status, created_by from dm_ot where id=@id", conn);
        own.Parameters.AddWithValue("@id", id);
        await using var rr = await own.ExecuteReaderAsync(ct);
        if (!await rr.ReadAsync(ct)) return "这条记录不存在";
        var st = rr.IsDBNull(0) ? "" : rr.GetString(0).Trim();
        var by = rr.IsDBNull(1) ? "" : rr.GetString(1).Trim();
        await rr.CloseAsync();

        var reviewer = user.DisplayName == "" ? user.Login : user.DisplayName;

        switch (action)
        {
            case "submit":
                if (st != "draft") return "只有草稿能提交";
                if (!string.Equals(by, user.Login, StringComparison.OrdinalIgnoreCase) && !user.CanReview)
                    return "只能提交自己填的";
                await using (var c = new SqlCommand(
                    "update dm_ot set status='submitted', submitted_at=getdate(), auto_hold=0, auto_approve_at=@aa where id=@id", conn))
                {
                    c.Parameters.AddWithValue("@id", id);
                    c.Parameters.AddWithValue("@aa", (object?)AutoStamp(autoDay) ?? DBNull.Value);
                    await c.ExecuteNonQueryAsync(ct);
                }
                return "";

            case "submit_all":
                // 把某个筛选条件下的草稿一起提交（列表页「全部提交」用）
                await using (var c = new SqlCommand(
                    "update dm_ot set status='submitted', submitted_at=getdate(), auto_hold=0, auto_approve_at=@aa " +
                    "where status='draft' and created_by=@me", conn))
                {
                    c.Parameters.AddWithValue("@me", user.Login);
                    c.Parameters.AddWithValue("@aa", (object?)AutoStamp(autoDay) ?? DBNull.Value);
                    await c.ExecuteNonQueryAsync(ct);
                }
                return "";

            case "approve":
            case "reject":
                if (!user.CanReview) return "没有审核权限";
                if (st != "submitted") return "只有待审核的记录能审";
                await using (var c = new SqlCommand(
                    "update dm_ot set status=@st, approve_emp=@ae, reviewed_by=@by, reviewed_at=getdate(), review_note=@n where id=@id", conn))
                {
                    c.Parameters.AddWithValue("@id", id);
                    c.Parameters.AddWithValue("@st", action == "approve" ? "approved" : "rejected");
                    c.Parameters.AddWithValue("@ae", reviewer);
                    c.Parameters.AddWithValue("@by", reviewer);
                    c.Parameters.AddWithValue("@n", note);
                    await c.ExecuteNonQueryAsync(ct);
                }
                return "";

            case "unapprove":
                // 反审核：管理员把「已通过」退回「待审核」，并且钉住不再被自动通过
                if (!user.IsAdmin) return "只有管理员能反审核";
                if (st != "approved") return "只有已通过的记录能反审核";
                await using (var c = new SqlCommand(
                    "update dm_ot set status='submitted', auto_hold=1, auto_approve_at=null, " +
                    " reviewed_by=@by, reviewed_at=getdate(), " +
                    " review_note=case when isnull(review_note,'')='' then @n else review_note + N'；' + @n end " +
                    "where id=@id", conn))
                {
                    c.Parameters.AddWithValue("@id", id);
                    c.Parameters.AddWithValue("@by", reviewer);
                    c.Parameters.AddWithValue("@n",
                        "反审核：" + (string.IsNullOrWhiteSpace(note) ? "未写原因" : note.Trim()) + $"（{reviewer}）");
                    await c.ExecuteNonQueryAsync(ct);
                }
                return "";

            case "delete":
                if (st != "draft" && !user.IsAdmin) return "只有草稿能删（管理员除外）";
                if (!user.CanReview && !string.Equals(by, user.Login, StringComparison.OrdinalIgnoreCase))
                    return "只能删自己填的";
                await using (var c = new SqlCommand("delete from dm_ot where id=@id", conn))
                {
                    c.Parameters.AddWithValue("@id", id);
                    await c.ExecuteNonQueryAsync(ct);
                }
                return "";

            default:
                return "不认识的动作";
        }
    }

    /// <summary>
    /// 按当前筛选导出 CSV。列头直接照旧系统，方便财务/HR 拿去对账或回填 timer_overtime：
    /// 工号,姓名,部门,加班日期,开始时间,小时,加班类型,倍数,状态,审批人,备注,录入人,录入时间
    /// </summary>
    public static async Task<string> ExportCsvAsync(
        string cs, OtUser user, string? status, string? fromDay, string? toDay, string? deptId, CancellationToken ct)
    {
        var types = await TypesAsync(cs, ct);
        var rows = await RowsAsync(cs, user, status, fromDay, toDay, deptId, null, ct, 5000);
        var sb = new StringBuilder();
        sb.AppendLine("工号,姓名,部门,加班日期,开始时间,小时,加班类型,倍数,状态,审批人,备注,录入人,录入时间");
        foreach (var r in rows)
            sb.AppendLine(string.Join(",",
                Csv(r.EmpId), Csv(r.EmpName), Csv(r.DeptName), PrettyDate(r.OtDate), PrettyTime(r.BegTime),
                r.Hours.ToString("0.##"), Csv(TypeText(r.OtType, types)), r.Factor.ToString("0.##"),
                Csv(StatusText(r.Status)), Csv(r.ApproveEmp), Csv(r.Note), Csv(r.CreatedBy),
                r.CreatedAt == DateTime.MinValue ? "" : r.CreatedAt.ToString("yyyy-MM-dd HH:mm")));
        return sb.ToString();
    }

    private static string Csv(string s) =>
        s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
