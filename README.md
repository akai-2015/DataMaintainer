# 数据维护助手（DataMaintainer）

WPF + .NET 10 的桌面小工具：按预设 SQL 定时修改 / 删除 SQL Server 与 Access（mdb/accdb）里的数据，**每次改动前自动备份，只保留最近 5 份**。

## 1. 它做什么

一次运行的固定流程（每个目标独立执行）：

1. **备份** —— SQL Server 走 `BACKUP DATABASE` 生成 `.bak`；Access 走整文件快照复制。
2. **清理旧备份** —— 同目录下按创建时间只留最新 5 份（份数可改）。
3. **执行预设语句** —— 该目标下所有启用的任务放在**一个事务**里，任一失败全部回滚。
4. **写日志** —— 界面实时显示，同时落盘到 `logs\yyyyMMdd.log`。

备份失败时**不会**执行任何修改，直接中止。

另外带一个「考勤与采集」页：中控考勤机 TCP 探活、打卡数据统计与明细查看、检测/采集留痕，详见 3.2。

## 2. 运行环境

| 场景 | 要求 |
| --- | --- |
| 用发布包运行 | Windows 10/11 x64，无需安装 .NET |
| 用源码运行 | .NET 10 SDK |
| 连 Access（mdb/accdb） | 安装 **Microsoft Access Database Engine 2016 Redistributable（x64）**，需管理员权限安装；装了 Office（64 位）一般已自带 |
| 连 SQL Server | 账号需有该库的备份权限（`db_backupoperator` 或更高） |

Access 引擎下载：<https://www.microsoft.com/download/details.aspx?id=54920>（选 `accessdatabaseengine_X64.exe`）。

## 2.1 第一次使用（安装包里的配置是空白的）

发布包里**不带 `config.json`**（只带 `config.sample.json`）：第一次启动会自动生成一份空白配置，目标名、5 张表的清空语句、替换授权码的语句、保留 5 份、定时间隔都已预设，但**连接信息一个都没填**。这样做的好处是升级时不会覆盖你已经填好的配置。第一次打开按下面三步走：

1. 点「设置…」→ 选中目标 → 类型选 `SqlServer`，在「连接串」里填自己的，例如
   `Server=服务器IP;Database=库名;User Id=账号;Password=密码;TrustServerCertificate=True;Encrypt=False`
2. 切到 Access 目标 → 点「浏览…」选 `.mdb`/`.accdb` 文件；数据库设了密码就在「密码」填；「备份到」留空即用程序目录下的 `Backups\目标名`。
3. 点「测试连接」通过后点「保存」，回主界面点「删除」「替换」即可。

> SQL Server 目标的「备份到」**可以留空**：程序会自动用服务器自己的默认备份目录（例如 `C:\Program Files\Microsoft SQL Server\MSSQL16.MSSQLSERVER\MSSQL\Backup`）。想自己指定就填服务器端路径（如 `D:\DataMaintainerBackup\库名`），填成本机路径也没关系，程序探测到服务器看不到会自动退回默认目录。

## 3. 界面用法

主界面是**左侧菜单 + 右侧内容**：左边切功能，右边是当前页。

左侧菜单：

- **数据维护**：删表、改授权码、备份、定时（见 3.1）。
- **考勤与采集**：中控考勤机探活 + 打卡记录查看（见 3.2）。
- **设置…**：数据库连接、备份与定时、授权码与升级、考勤与采集、语句（见下面）。
- **备份目录** / **日志**：直接打开对应文件夹。
- **检查升级**：读 GitHub 上的最新版本，有新版本就下载、替换文件、自动重启；**不用填仓库、Token 或清单地址**，升级源已内置在程序里。
- 菜单底部显示当前版本和当前目标。

### 3.1 数据维护

- **目标**：一个目标 = 一个数据库。可以建多个（SQL 库 + mdb），定时执行时依次处理所有目标。
- **删除**：一键清空预设的表（SQL Server 顺带把自增重置为 1）。点击后先弹确认框列出要清空的表，确认才开始。
- **替换**：把 `app_para` 里 `para_id = soft_ver_auth` 的 `para_value` 改成「设置」里填的授权码。
- 两个按钮都只作用于**当前目标**，执行前必定先备份；**备份失败直接中止，不会改数据**。
- **备份**：只备份不改数据。
- **开始定时**：按「定时间隔」循环，到点对每个目标依次执行「删除 + 替换」（同样先备份）；程序开着才生效。

### 3.2 考勤与采集

对接中控（ZK 协议）考勤机，端口默认 4370，只读不写设备：

- **统计卡**：设备在线数（TCP 探活）、近 7 天打卡条数 / 今日条数 / 最新打卡日期、最近检测时间、最近采集时间。
- **考勤机列表**：名称、IP、在线状态与耗时、位置、源编号（对应 `timer_original_rec.source_id`）。
- **立即检测**：逐台 TCP 探活，几秒出结果并留痕。
- **立即采集**：先探活，再核对人力资源系统库里的打卡正本 `timer_original_rec`，把条数写进采集记录。**打卡数据本来就在库里（服务端 tmzkems2 在采），这里只探活 + 对账，不重复搬运**，避免重复写。
- **自动定时**：勾上后按「检测间隔 / 采集间隔」自动跑（默认 5 / 10 分钟）；只有停在本页时才跑，切走或关程序即停。勾选状态会存进 `config.json`。
- **打卡明细**：按日期查当天打卡（工号 / 卡号 / 姓名 / 部门 / 日期 / 打卡时刻 / 设备），最多 500 条，可**导出 CSV**（UTF-8 带 BOM，Excel 打开不乱码）。
- 检测 / 采集记录存在 `logs\attendance-runs.json`，界面显示最近 20 条。

### 3.3 采集完成弹窗 · 处理 · 服务与网页（1.9.0 新增）

**采集完成弹窗**：采集一跑完就弹一个小窗，**逐台交代每台考勤机采到多少条**——今日条数、比上次多多少、最近一条打卡时间；底部一行是合计（今日各机合计 / 本次新增 / 近 7 天打卡正本）。想直接去 HR 入账就点「去 HR 处理」，弹窗关掉点「我知道了」即可。手动采集和定时采集都会弹，两个开关在 设置 →「接口与网页」。

**处理**：页头「立即采集」右边那颗「处理 ↗」就是 HR 客户端里「打卡记录日常处理」的那个**处理**（生成日台账），不是本工具自己算的考勤汇总。HR 那个 Delphi 界面没有 UIA/菜单，程序化代点不可靠，所以做成两步：
1. 点「处理」→ 程序把 HR 客户端的「打卡记录日常处理」窗口**叫到最前**（HR 没开就先 `oclient.exe` 启动它）；没那么快，最多等 40 秒。
2. 你在 HR 里点「处理」生成台账，回来后程序**自动对账**：我们算出今天该出勤的人 vs HR 日台账 `timer_list` 已有的人，差多少人、具体哪几个工号还没进台账，一屏列清。

**服务与网页**：一个端口两路，给智能体和网页用（默认 `18080`，被占用会自动往后顺延 +1…+9，页面上显示实际端口）。
- `/mcp`：MCP 服务（JSON-RPC 2.0，协议版本 `2025-06-18`），豆包、Cherry Studio、Claude 这类客户端把地址贴进去就能用。共 9 个工具：
  `attendance_devices`（逐台在线/今日/近 7 天/最后一条）、`attendance_stats`、`attendance_punches`、`attendance_summary`、`attendance_collect`（触发一次采集）、`hr_process_open`（叫 HR 窗口）、`hr_reconcile`（对账）、`overtime_list`、`overtime_stats`。
  客户端 JSON 片段在页面上直接可复制。
- `/ot`：**加班单网页填报**。各部门文员登录后填单（部门 / 申请人 / 日期 / 起止时间 / 时长自动算 / 事由 / 人员明细），提交 → 主管或管理员在「待审核」里通过或驳回 → 通过的可以导出 CSV。
  - 账号三级：`clerk` 文员（只看自己、只填本部门）、`manager` 主管（看全部、能审核）、`admin` 管理员（再加开账号、停用账号）。不在网页注册，**由管理员在「账号」里开**。
  - 没账号时自动种一个 `admin / admin123`，登录后请立刻改。
  - 数据表：`dm_ot_user / dm_ot_form / dm_ot_item`（建在「数据库连接」里第一个 SQL Server 库上，不动 HR 自己的表）。
- 权限与开关在 设置 →「接口与网页」：启用本机服务、端口、开放 MCP（可填令牌，填了就要求 `Authorization: Bearer`）、开放加班单网页、加班单库连接串（留空 = 用第一个 SQL Server 目标）。

**设置窗口（点「设置…」打开）**

- **数据库连接**：目标的新建/删除/切换、名称、类型、连接串、MDB 路径、**MDB 密码**、备份目录，以及「测试连接」。
  - 类型选 `Access` 时「密码」框可填；类型是 `SQL Server` 时该框自动禁用（SQL 的密码写在连接串里）。
  - 填了密码后，连接串会自动带上 `Jet OLEDB:Database Password=...`，备份（整文件复制）、测试连接、执行都无需另外设置。
  - 密码以明文保存在 `config.json` 的 `MdbPassword` 字段，仅用于连库；文件请放在受控目录。
  - 老 `.mdb`（Jet 4.0）只能用 **32 位（x86）包**；SQL Server 用 x64 包。
- **备份与定时**：保留备份份数、定时间隔、命令超时、跳过备份、启动后自动开始定时。
- **授权码与升级**：
  - **默认授权码**：某个目标没单独填授权码时用它。它存在 `config.json` 的 `AuthCode`。
  - **启动时自动检查更新**：勾上后每次启动后台静默检查，有新版才弹窗；检查失败只写日志。
  - **升级源不用填**：程序内置 `akai-2015/DataMaintainer`，点左侧「检查升级」即可。要让别人也能升级，这个仓库需要是 **Public**，并且发布 Release 时把 `win-x64` 那个 zip 作为附件上传。
- **考勤与采集**：检测间隔、采集间隔、探活超时、「打卡明细用这个库」（留空 = 用「数据库连接」里第一个 SQL Server 目标），以及**考勤机清单**——一行一台，格式 `IP,名称,源编号,位置`：
  ```
  192.168.50.93,生产一科,1,生产一科车间
  ```
- **语句（高级）**：左边列出两个按钮下的条目（删除 · 清空 xxx / 替换 · 修改授权码），右边可查看和修改该条实际执行的 SQL。一般不用动；`{AUTH_CODE}` 会在运行时换成设置里的授权码。
- **接口与网页**：启用本机服务（端口，被占用自动顺延）、开放 MCP（可选令牌）、开放加班单网页（库连接串留空即用第一个 SQL 目标）、采集完成弹窗的两个开关、HR 客户端四项（启动器路径 / 进程名 / 窗口标题 / 窗体类名，一般不用改）。
- 点「保存」才写回 `config.json`，点「取消」整份丢弃。


## 4. SQL 占位符

写死的日期每次都要改太麻烦，语句里可直接用：

| 占位符 | 替换结果（示例） |
| --- | --- |
| `{TODAY}` | 2026-12-15 |
| `{YESTERDAY}` | 2026-12-14 |
| `{TOMORROW}` | 2026-12-16 |
| `{NOW}` | 2026-12-15 17:45:00 |
| `{MONTH_START}` | 2026-12-01 |
| `{YEAR_START}` | 2026-01-01 |

示例：

```sql
-- 修改：把昨天以前的订单状态置为已完成
UPDATE dbo.[Order] SET Status = 2 WHERE Status = 1 AND CreateTime < '{YESTERDAY}'

-- 删除：清理今天的同步日志
DELETE FROM dbo.SyncLog WHERE LogTime < '{TODAY}'

-- 预览统计（可选，返回单个数字，执行前记进日志）
SELECT COUNT(*) FROM dbo.SyncLog WHERE LogTime < '{TODAY}'
```

Access 写法同理，只是表名/字段名用方括号包起来更稳：

```sql
UPDATE [Ledger] SET [Exported] = True WHERE [ExportDate] < '{YESTERDAY}'
```

## 5. 配置文件

`config.json` 就在 exe 旁边，界面保存时自动写回；也可以直接改文本（支持 `//` 注释和尾逗号）。

```jsonc
{
  "BackupRoot": "Backups",      // 备份根目录，相对路径按 exe 目录
  "KeepBackups": 5,             // 每个目标保留几份
  "IntervalMinutes": 60,        // 定时间隔
  "AutoStartSchedule": false,   // 启动后自动开始定时
  "CommandTimeoutSeconds": 120, // 单条 SQL 超时
  "AuthCode": "",               // 默认授权码（目标里没单独填时用它）
  "Update": {                   // 在线升级（源内置，一般不用改）
    "Repository": "akai-2015/DataMaintainer",  // 内置的 GitHub 仓库
    "CheckOnStartup": true      // 启动时自动检查
  },
  "Targets": [
    {
      "Name": "业务库",
      "Type": "SqlServer",       // SqlServer / Access
      "ConnectionString": "Server=127.0.0.1;Database=YourDb;User Id=sa;Password=***;TrustServerCertificate=True;Encrypt=False",
      "MdbPath": "",
      "MdbPassword": "",
      "BackupDirectory": "",     // 留空用 BackupRoot\目标名
      "SkipBackup": false,
      "Tasks": [
        {
          "Enabled": true,
          "Name": "清空 mup_lic",                   // 表名提示
          "Action": "Delete",                       // Delete = 归“删除”按钮；Replace = 归“替换”按钮
          "Description": "删除表中全部数据",          // 日志/确认框里的说明
          "Kind": "Delete",
          "Sql": "DELETE FROM dbo.[mup_lic];",
          "PreviewSql": ""
        },
        {
          "Enabled": true,
          "Name": "修改授权码 soft_ver_auth",
          "Action": "Replace",
          "Description": "把 app_para 中 para_id=soft_ver_auth 的值改成上方填写的“新的授权码”",
          "Kind": "Update",
          "Sql": "UPDATE dbo.app_para SET para_value = '{AUTH_CODE}' WHERE para_id = 'soft_ver_auth';",
          "PreviewSql": ""
        }
      ]
    }
  ]
}
```

`{AUTH_CODE}` 是内置占位符：执行前会替换成界面里填的「新的授权码」，没填就跳过这条并写日志。

## 6. 备份与恢复

- 备份文件命名：`库名_20261215_174548_255.bak` / `ledger_20261215_174548_255.mdb`（秒 + 毫秒，避免重名）。
- 保留 5 份即最多 5 次运行的历史，第 6 次运行会删掉最旧的一份。
- Access 的备份在本地目录，程序自己按数量删。
- **SQL Server 的备份在服务器上**，本地删不到，程序会连到服务器读备份文件头里的真实完成时间（`RESTORE HEADERONLY`），再用 `master.dbo.xp_delete_file` 从最旧的一份开始删，一次一份，删到只剩 5 份为止。
- 「备份到」怎么填（1.5.0 起更省心）：
  - **留空**：程序自动问服务器要默认备份目录（`InstanceDefaultBackupPath`，取不到再查注册表 `BackupDirectory`），例如 `C:\Program Files\Microsoft SQL Server\MSSQL16.MSSQLSERVER\MSSQL\Backup`，然后在那里备份。
  - **填了本机路径**：程序先用 `xp_fileexist` 问服务器「你看得到这个目录吗」，看不到就自动改用服务器默认目录，日志里会写一行，不再直接失败。
  - **填服务器端路径**（推荐，便于找文件）：例如 `D:\DataMaintainerBackup\ihr_db`，服务器上不存在这个目录时仍会退回默认目录。
- 恢复 SQL Server：`RESTORE DATABASE [YourDb] FROM DISK = N'...bak' WITH REPLACE`。
- 恢复 Access：关掉程序，把对应 `.mdb` 快照复制回原路径覆盖即可。

## 7. 常见问题

**「28000 登录失败」/「provider is not registered」**
SQL 看账号密码与实例名；Access 看驱动：程序会依次试 `ACE 16.0` → `ACE 12.0` → `Microsoft.Jet.OLEDB.4.0`。本机没装 ACE 时，老 .mdb 用 **x86 版**（`publish-x86\DataMaintainer.exe`）就能直连，x64 版需要另装 Access 数据库引擎。

**Access 带密码打不开**
在「设置 → 目标 → 密码」里填 mdb 的数据库密码（对应连接串里的 `Jet OLEDB:Database Password`），留空表示无密码。

**SQL Server 备份报「拒绝访问」**
`BACKUP DATABASE` 是由 SQL Server 服务账号写文件，不是当前用户。把备份目录设成服务账号可写的路径（或共享），必要时给 `NT SERVICE\MSSQLSERVER` 授权。

**SQL Server Express 备份报「不支持 WITH COMPRESSION」**
Express 版不支持备份压缩，程序默认不压缩，不用管；自己手写 `BACKUP` 时也别加 `COMPRESSION`。

**清空表时报「不包含标识列」**
老版本语句里写死了 `DBCC CHECKIDENT`。现在 SQL 目标的清空语句带条件判断，表没有自增列就跳过重置（`config.sample.json` 里就是这份写法）。

**两个库的授权码不一样**
每个目标在「设置 → 数据库连接 → 授权码」里有自己的授权码，点「替换」只会把当前选中那个库的值写成它自己的码，两个库互不影响。目标里留空时才用下面的「默认授权码」。

**Access 备份报「文件被占用」**
说明有别的程序以独占方式打开了 mdb（比如 Access 客户端、某个老系统）。关掉后再跑，或让源程序以共享模式打开。

**定时没触发**
定时靠程序自身的计时器，程序必须开着；电脑休眠/睡眠期间不会跑。可以把它放进「启动」文件夹或加一个登录时触发的计划任务。

**服务器端旧备份删不掉**
清理只删「本程序命名规则生成的 .bak」，且需要 `sa` 之类有 `xp_delete_file` 权限的账号；删不动会在日志里写明原因，备份本身不受影响。

## 8. 构建与发布

```powershell
# 调试运行
dotnet run --project DataMaintainer.csproj

# 生成免安装运行包（自包含，目标机不需要装 .NET）
dotnet publish DataMaintainer.csproj -c Release -r win-x64 --self-contained true -o publish
```

发布目录里的 `DataMaintainer.exe` 双击即用，`config.json` 是空白模板，第一次按上面 2.1 节填一遍即可。

## 9. 上传 GitHub 与发布新版本

仓库已建好并已设为 **Public**：<https://github.com/akai-2015/DataMaintainer>，当前已发布 `v1.5.1`（含 win-x64 / win-x86 两个 zip 附件）。二进制文件（Assets 图标）和 60MB 的包没法用命令行代传，用下面两个脚本一趟搞定。Token 在 GitHub → Settings → Developer settings → Personal access tokens 生成，勾 `repo` 权限即可。

```powershell
# ① 首次把本地源码推到 GitHub（含 Assets）
.\推送到GitHub.ps1 -Token ghp_xxxxxxxx

# ② 以后每发一版：编译 + 打包 + 建 Release + 上传 zip
.\发布新版本.ps1 -Token ghp_xxxxxxxx -Version 1.4.0 -Notes "界面只留删除/替换/升级"
```

发完之后，程序里点「升级」就能看到新版本并下载升级。几个点：

- 程序读的是 **Latest Release 里的 `.zip` 附件**（优先 `win-x64`），所以发版一定要挂 zip。
- 升级源内置在程序里，界面上不用填任何参数；但**仓库必须是 Public**，否则客户端匿名读不到 Release，会提示“还取不到升级包”。注意公有仓库别再往里提交带真实连接信息的 `config.json`（用 `config.sample.json` 代替）。
- 升级过程：下载到 `%TEMP%\DataMaintainerUpdate\` → 生成一次性 PowerShell 脚本 → 程序退出 → 脚本解压覆盖程序目录 → 重新拉起 exe。过程日志在 `%TEMP%\DataMaintainerUpdate\apply.log`，失败可以直接手动解压那个 zip 覆盖。

## 10. 代码结构

```
DataMaintainer/
├─ MainWindow.xaml(.cs)        左侧菜单 + 右侧内容，定时调度、升级入口
├─ SettingsWindow.xaml(.cs)    设置：连接 / 备份定时 / 授权码与升级 / 考勤与采集 / 接口与网页 / 语句
├─ Views/AttendanceView.xaml(.cs)  考勤与采集页：探活、打卡明细、考勤汇总、采集记录、处理
├─ Views/CollectDoneWindow.xaml(.cs)   采集完成弹窗（逐台条数）
├─ Views/HrProcessWindow.xaml(.cs)     处理：HR 台账对账
├─ Views/WebServiceView.xaml(.cs)      服务与网页页：MCP 地址、工具清单、加班单入口
├─ Web/ot.html                 加班单网页（单文件 SPA，内嵌进程序）
├─ Models/Settings.cs          配置模型（AppConfig / TargetConfig / MaintenanceTask / UpdateSettings / AttendanceSettings / WebSettings / AttDevice）
├─ Models/SqlTemplate.cs       日期占位符替换
└─ Services/
   ├─ ConfigService.cs         config.json 读写
   ├─ AttendanceService.cs     考勤机探活、打卡统计与明细、采集记录、逐台条数
   ├─ HrBridgeService.cs       把 HR「打卡记录日常处理」叫到最前、跟 timer_list 对账
   ├─ WebHostService.cs        Kestrel：/mcp（JSON-RPC）、/ot（加班单网页 + API）
   ├─ McpTools.cs              MCP 工具清单（9 个）与描述
   ├─ OvertimeService.cs       加班单账号 / 单据 / 明细 / 审核 / CSV
   ├─ BackupService.cs         整库备份 / mdb 快照 / 保留份数清理
   ├─ DatabaseService.cs       连接、预览统计、事务执行
   ├─ RunnerService.cs         备份→清理→执行 的编排
   ├─ UpdateService.cs         版本比对、下载升级包、替换后重启
   └─ LogService.cs            界面 + 文件日志
```

## 11. 版本变更

**1.9.0（2026-12-16）**
- 新增**采集完成弹窗**：采集跑完弹窗，逐台列「今日条数 / 本次新增 / 最近一条」，底部给合计；手动与定时可分别开关（`attendance.showCollectPopup / popupOnScheduledToo`，默认都开）。弹窗里可一键「去 HR 处理」。
- 「立即采集」右边新增**处理**按钮：语义就是 HR 客户端里的「打卡记录日常处理」（生成日台账），不是本工具自己算的考勤汇总。点它会先把 HR 那个窗口叫到最前（没开就启动 `oclient.exe`），你点完 HR 的「处理」后程序**自动对账**（我们算的人 vs `timer_list` 已入账的人，列出未进台账的工号）。
- 新增**服务与网页**页 + `/mcp` **MCP 服务**（JSON-RPC 2.0，协议 `2025-06-18`，9 个工具），豆包 / Cherry Studio / Claude 这类客户端粘贴地址即用；页面上给出现成 JSON 配置和一键复制。
- 新增 `/ot` **加班单网页填报**：各部门文员登录填单（部门 / 申请人 / 日期 / 起止 / 时长 / 事由 / 人员明细），主管审核通过或驳回，已通过的导出 CSV；账号分 clerk / manager / admin 三级，由管理员开号；表 `dm_ot_user / dm_ot_form / dm_ot_item` 建在 SQL 库上，不动 HR 的表。
- 单端口两路（`/mcp` + `/ot`），端口被占用（含系统保留）自动顺延 +1…+9 并在界面显示实际端口；MCP 可选 `Bearer` 令牌。
- 设置新增「接口与网页」分类：服务开关、端口、MCP 令牌、加班单网页开关、采集弹窗开关、HR 客户端四项。
- 界面延续 1.7 的样式体系，新增的弹窗 / 对账窗 / 服务页全部走同一套色板与控件样式。

**1.8.1（2026-12-16）**
- 新增**采集完成后自动处理打卡数据**：不管手动点「立即采集」还是后台定时采集，跑完立刻按「人 × 日」折一遍考勤（首次/末次打卡、工时、迟到早退、缺卡），并把页面自动切到「考勤汇总」直接看结果，不用再手动刷新。
- 处理结果同时：写界面日志（`[考勤] 采集后处理：12-10~12-16 处理 1,092 人日 / 出勤 203 人 / 工时 10,783.1 h / 异常 179 条 / 进行中 192`）、在「检测 / 采集记录」里留一条类型为 **处理** 的痕迹、状态条右侧显示「采集后处理 7 天」。
- 开关与范围在 设置 →「考勤与采集」→ **采集完成后自动处理打卡数据**（默认开）+ **处理天数**（默认 7 天，含当天往前推；对应配置 `attendance.autoProcess / processDays`）。
- 全程只读 `timer_original_rec / emp / emp_dept`，**不写 HR 的任何表**；入账仍由人在 HR 里做。

**1.8.0（2026-12-16）**
- 「考勤与采集」页新增**考勤汇总**（打卡明细右侧的分段切换）：把打卡正本按「人 + 日」折成一行，直接给出**上班（首次打卡）/ 下班（末次打卡）/ 工时 / 打卡次数 / 判定**，不用再自己看流水对时间。
- 判定口径可配：设置 →「考勤与采集」→ **考勤汇总口径**（上班时间 `08:00`、下班时间 `17:30`、宽容 `5` 分钟，对应配置 `attendance.shiftStart / shiftEnd / graceMinutes`）。迟到 = 首次打卡晚于上班+宽容；早退 = 末次打卡早于下班−宽容；只打一次卡记「缺卡」。
- 今天还没到下班点的人标「**进行中**」，不算异常，避免把当天还没打卡下班的人误判成缺卡/早退；历史日期照常判缺卡、早退。
- 汇总头部给出 **处理人日 / 出勤人数 / 工时合计 / 异常条数 / 进行中**，右侧有颜色图例；异常行整行淡红（缺卡）或淡黄（迟到·早退）。
- 支持**只看异常**一键过滤，**导出 CSV**（文件名 `考勤汇总_起止日期.csv`，含班次口径表头，UTF-8 BOM 可直接用 Excel 打开）；不自动写库，导出后人工入账。
- 部门列改为显示**部门名称**（关联 `emp_dept`，如「模切科 / 制造部」），打卡明细页同步生效；日期区间与班次口径在工具条上直接可见。

**1.7.0（2026-12-16）**
- 界面整体改版（「数据运维台」风格）：深墨蓝左侧导航 + 冷白工作区，统一色板与圆角；按钮/导航/输入框/表格全部换成模板化样式，悬停、按下、焦点都有 120–180ms 过渡；切页 160ms 淡入。
- 主界面左栏底部显示**定时采集状态**（检测/采集间隔）与当前目标；「考勤与采集」菜单右侧显示在线设备数徽标（如 `5/5`）。
- **定时采集改成全局后台任务**：在主窗口用 `DispatcherTimer` 每分钟检查一次，到点执行探活/采集，切到「数据维护」页、甚至不看考勤页也照常跑；启动时若已开启会立刻跑一次。结果同时写日志（`[考勤] 定时采集：…`）和 `logs\attendance-runs.json`。
- 设置窗口改为**左侧分类 + 右侧内容**的二级菜单：连接目标 / 备份与定时 / 授权码与升级 / 考勤与采集 / **高级 · 语句**。语句默认不在主流程里，需要时才点「高级 · 语句」。
- 「考勤与采集」分类新增**启用定时采集**勾选（对应配置 `attendance.autoRefresh`），勾上后左侧导航底部实时显示定时状态；保存设置立即生效，不必重启。
- 主界面「维护操作」卡底部新增目标类型 / 预设动作数 / 备份保留份数三项摘要。

**1.6.0（2026-12-16）**
- 新增「考勤与采集」模块：中控（ZK）考勤机 TCP 4370 探活、在线状态与耗时、近 7 天/今日打卡统计、按日期查打卡明细（工号/卡号/姓名/部门/时刻/设备，最多 500 条）、导出 CSV、检测与采集留痕（`logs\attendance-runs.json`）。
- 「采集」语义与人力系统一致：打卡正本在库里（`timer_original_rec`，服务端 tmzkems2 在采），程序只探活 + 对账，不重复搬运数据。
- 界面改成**左侧菜单 + 右侧内容**：数据维护 / 考勤与采集两个页，设置、备份目录、日志、检查升级收进菜单；菜单底部显示版本与当前目标。
- 设置窗口新增「考勤与采集」块：检测间隔、采集间隔、探活超时、打卡明细用哪个库、考勤机清单（`IP,名称,源编号,位置` 一行一台）；顶部设置区改为可滚动，语句区固定高度。
- 打卡明细连接串留空时自动用「数据库连接」里第一个 SQL Server 目标。

**1.5.1（2026-12-16）**
- 修掉升级时把**用户已填好的 `config.json` 覆盖成空白模板**的问题：发布包不再内含 `config.json`（只带 `config.sample.json`，第一次启动自动生成空白配置），升级解压自然不会动你的配置；升级脚本另外再加一道保险——解压前备份现有 `config.json`、解压后原样还原。

**1.5.0（2026-12-16）**
- 修掉「备份失败，本次修改已中止：无法打开备份设备 … 操作系统错误 3」：SQL Server 的备份是**服务器**在写文件，之前的默认目录落在了本机程序目录下，服务器看不到。
- 「备份到」留空时改为自动取服务器默认备份目录（`InstanceDefaultBackupPath` → 注册表 `BackupDirectory`），并在日志里写明最终用的服务器路径。
- 「备份到」填成本机路径时，先用 `xp_fileexist` 探测服务器是否可见，看不到就自动改用服务器默认目录，不再直接失败（日志会写一行说明）。
- 备份真失败时（3201/5120）给出可操作提示：去设置里填服务器端路径，或清空让程序自动选目录。
- 保存设置时，若还有 SQL 目标没填「备份到」，会弹一次提示说明上面的规则。

**1.4.0（2026-12-16）**
- 升级改成**一键**：主界面「升 级」按钮直接查 GitHub → 下载 → 替换 → 重启；设置里删掉了「GitHub 仓库 / Token / 自定义清单」三项，升级源内置，不用填任何东西。
- 设置窗口的「授权码与升级」现在只剩「默认授权码」「启动时自动检查更新」和版本号。

**1.3.0（2026-12-16）**
- 授权码改成**每个目标一份**：设置里「数据库连接 → 授权码」填这个库自己的码，替换时只写当前选中的库；留空才回落到「授权码与升级」里的默认授权码。
- 主界面提示会显示当前目标实际用的码（只露头尾），切换目标即变。

**1.2.0（2026-12-16）**
- Access 连接串加了 `Microsoft.Jet.OLEDB.4.0` 回退：没装 ACE 的机器用 x86 版即可直连老 .mdb；带密码的 mdb 在设置里填密码即可。
- SQL Server 清空语句改为条件式 `DBCC CHECKIDENT`：表没有自增列时不再报「不包含标识列」。
- SQL Server 旧备份清理重写：读备份文件头的真实完成时间，一次删一份，精确保留 `KeepBackups` 份（Express 版同样可用）。
- 新增 x86 运行包（`publish-x86`），用于免安装 Access 引擎直连老 mdb。
- 新增 `config.sample.json`：干净的示例配置，两个目标各自带正确语句。

**1.1.0**
- 授权码移到「设置」、新增检查更新 / 自动升级 / GitHub 仓库配置。
- 界面收成「删除」「替换」两个按钮，SQL 全部收进设置。



