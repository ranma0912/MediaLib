# MediaLib 网络安全与数据库安全检测报告

- 检测对象：MediaLib 媒体文件管理工具 V1.0.14（发布包 `MediaLib-发布包-V1.0.14.zip`）
- 检测日期：2026-12-13
- 检测范围：后端源码（5318 行 / 29 个 .cs 文件）、前端依赖、配置文件、部署脚本；发布包解压后的隔离运行实例
- 检测方式：静态代码审计 + 依赖版本核对 + 隔离环境动态验证（黑盒）
- 隔离环境：发布包解压至临时目录，端口 5097，使用**全新空库**（未复制生产数据，避免生产凭据进入临时环境）
- 说明：检测全程未触碰生产服务，生产 `D:/MediaLib/MediaLib.dll` 哈希保持 `f4183388…`（V1.0.13）不变；隔离环境与测试进程已清理。

---

## 一、总体结论

项目整体安全基线**良好**：认证采用 PBKDF2（10 万次迭代 + 随机盐 + 固定时间比较），权限矩阵 R1–R4 经动态验证真实生效，数据库访问全部参数化且动态 SQL 有白名单，凭据使用 DataProtection 加密且导出/导入均排除凭据，Cookie 具备 HttpOnly + SameSite=Lax，错误处理不泄露堆栈，未发现 SQL 注入、XSS 注入点、命令注入、文件上传漏洞。

本次检测共发现 **6 项问题**，其中 **高风险 1 项、中风险 3 项、低风险 2 项**。高风险项为"备份恢复接口接受任意文件路径"，属于需要优先修复的越界访问控制缺陷。其余问题集中在认证加固（默认口令、登录限速）、信息暴露（匿名健康检查）与传输/会话保护层面。

| 等级 | 数量 | 概述 |
|---|---|---|
| 高 | 1 | 备份恢复接口可读取应用目录外任意文件覆盖数据库 |
| 中 | 3 | 默认口令且公开于文档；登录无限速/锁定；匿名健康检查暴露内部状态 |
| 低 | 2 | 数据库版本端点未做授权；全 HTTP 明文 + 会话 7 天长期有效 |

> 部署场景提示：本系统默认监听 `0.0.0.0:5080` 的明文 HTTP。手册已建议生产环境通过反向代理启用 HTTPS 并限制来源 IP。以下风险的实际严重度取决于网络暴露面——仅在可信内网使用时，部分风险等级可下调。

---

## 二、问题清单

### 【高】SEC-001 备份恢复接口接受任意路径，可将外部文件覆盖为数据库

- **位置**：`src/MediaLib/Services/MaintenanceService.cs` `RestoreAsync(string backupPath)`（第 58–65 行）；端点 `POST /api/maintenance/restore`（Api.cs 第 651 行，权限 `config`/R4）
- **现象（动态已复现）**：接口仅校验 `File.Exists(backupPath)`，未限制路径必须位于备份目录 `app_data/backups` 内。以 R4 身份提交 `{"path":"C:\\Windows\\win.ini"}` 返回 `200 {"restored":true}`，该文件被直接 `File.Copy` 覆盖到数据库路径。
- **影响**：拥有 R4 权限的用户（或凭据泄露的攻击者）可用任意文本/二进制文件覆盖 `medialib.db`，造成**数据库完整性破坏与拒绝服务**；配合可上传/可写的本地文件，理论上可注入恶意 SQLite 文件。虽然操作前会自动备份 `.before-restore`，但攻击面本身不应存在。
- **根因**：缺少"目标路径必须在备份目录内"的目录约束校验（project 已有 `PathUtil.IsStrictChild` 可复用）。
- **建议修复**：
  1. 用 `PathUtil.Normalize` 规范化入参，并要求 `PathUtil.IsStrictChild(AppPaths.BackupsDir, path)` 为真，否则拒绝；
  2. 校验文件名符合备份命名格式 `medialib-yyyyMMdd-HHmmss.db`；
  3. 拒绝重解析点（`PathUtil.HasReparsePoint`）与符号链接指向目录外的文件；
  4. 恢复前校验文件头是否为合法 SQLite 文件（前 16 字节 `SQLite format 3\0`）。
- **优先级**：最高，建议下次打包优先纳入。

### 【中】SEC-002 默认管理员口令固定且公开于文档与源码

- **位置**：`src/MediaLib/Auth/AuthService.cs` 第 34 行 `CreateUserAsync("admin", "MediaLib@2026", ...)`；安装部署手册第五章、README 均写明默认口令。
- **现象（动态已复现）**：全新库首次启动自动创建 `admin / MediaLib@2026`（R4），使用该口令登录成功。
- **影响**：若部署后未及时改密，任何能访问 5080 端口的人可直接获得最高权限 R4。口令公开于交付文档，属于"人尽皆知"的默认凭据。
- **建议修复**：
  1. 首次启动时生成随机初始口令并输出到控制台/日志（仅一次），强制首次登录改密；
  2. 或在管理端增加"首次登录必须修改口令"的强制流程（当前改密端点已存在，但未强制）；
  3. 短期缓解：部署手册/README 已提示"登录后应立即修改口令"，请在所有生产机上确认口令已更改，并将该提示提升为安装步骤中的强制检查项。
- **优先级**：高（部署流程层面可立即缓解）。

### 【中】SEC-003 登录接口无限速、无账户锁定、无验证码

- **位置**：`src/MediaLib/Endpoints/Api.cs` `POST /api/auth/login`（第 106–122 行）；`AuthService.VerifyAsync`
- **现象（动态已复现）**：连续 12 次错误口令请求均返回 401，无 429/锁定；随后正确口令仍可登录（200）。失败的登录尝试**未写入审计日志**（`AuditAsync` 仅在成功时调用）。
- **影响**：可对任意账号进行在线暴力破解/口令喷洒，且失败尝试无审计留痕，难以及时发现攻击。PBKDF2 的高计算成本在一定程度上抬高了爆破成本，但不改变无限速的事实。
- **建议修复**：
  1. 按 IP + 用户名维度做失败计数与指数退避（如 5 次失败后锁定 15 分钟），成功后清零；
  2. 失败登录写入 `audit_logs`（脱敏：记录用户名与来源 IP，不记录口令）；
  3. 内网部署可在反向代理层增加速率限制作为补偿控制。
- **优先级**：中高。

### 【中】SEC-004 匿名可访问 `/health/ready`，暴露内部运行指标

- **位置**：`src/MediaLib/Program.cs` 第 169 行 `app.MapGet("/health/ready", ...)`，无 `Require()`、无 `AllowAnonymous()` 显式声明（默认匿名可访问）。
- **现象（动态已复现）**：未登录请求返回 200，含 `uptimeSeconds`、文件数、FTS 行数、待匹配数、活动任务数、待处理事件数、配置版本、近 24 小时错误数。
- **影响**：信息泄露。攻击者可借此判断系统运行状态与数据量，辅助侦察；虽不含敏感数据本身，但不应无条件公开。
- **建议修复**：为 `/health/ready` 增加 `ctx.Require("view")`（或 `RequireAuthorization()`）；容器/代理健康探测改用 `/health/live`（保持匿名，仅返回 OK）。
- **优先级**：中。

### 【低】SEC-005 `/api/maintenance/migrations` 未做授权检查

- **位置**：`src/MediaLib/Endpoints/Api.cs` 第 659–660 行
- **现象（动态已复现）**：未登录请求返回 `200 {"version":0,"applied":true}`，是全部 API 中**唯一遗漏** `ctx.Require()` 的端点（其余均已声明，公开端点显式 `AllowAnonymous`）。
- **影响**：泄露数据库 schema 版本号，信息敏感度低；但属于授权缺失的一致性缺陷。
- **建议修复**：补充 `ctx.Require("config")`。
- **优先级**：中低（与 SEC-004 一并修复）。

### 【低】SEC-006 全 HTTP 明文传输 + 会话有效期 7 天

- **位置**：`src/MediaLib/appsettings.json`（`http://0.0.0.0:5080`）；`Program.cs` Cookie 配置 `SameAsRequest`、`ExpiresUtc = UtcNow.AddDays(7)`、`IsPersistent = true`
- **现象**：默认无任何加密传输；Cookie `SecurePolicy=SameAsRequest` 在 HTTP 下不加 `Secure` 标记（属性本身正确，是 HTTP 环境的必然结果）；会话 Cookie 持久化 7 天。
- **影响**：口令与会话 Cookie 在传输中明文，同网段可嗅探；7 天长期会话增加 Cookie 被盗后的可用窗口。CORS 未开放（无 `Access-Control-Allow-Origin`），SameSite=Lax 可阻止典型跨站 POST，CSRF 风险可控。
- **建议修复**：
  1. 生产环境按手册建议通过反向代理启用 HTTPS，并将 `SecurePolicy` 改为 `Always`；
  2. 结合使用场景缩短 `ExpireTimeSpan`（如 12–24 小时）；
  3. 非必要不将服务直接暴露到公网，防火墙仅放行可信来源。
- **优先级**：取决于部署网络环境；公网/不可信内网应提高优先级。

---

## 三、已验证通过的安全控制（Positive Findings）

| 控制项 | 验证结论 |
|---|---|
| 口令存储 | PBKDF2-SHA256、10 万次迭代、每用户随机 16 字节盐、固定时间比较，符合业界规范 |
| 认证会话 | Cookie HttpOnly + SameSite=Lax；签名由 DataProtection 保护，密钥落盘 `app_data/keys` |
| 权限矩阵 | R1 只读用户越权访问 config/roles/audit/scans 均返回 403；只读端点返回 200；矩阵真实生效 |
| 未授权访问 | 全部写操作端点（backup/restore/reindex/config import/scans/change-password）未登录均返回 401 |
| SignalR Hub | `ProgressHub` 标注 `[Authorize]`，未授权返回 401 |
| SQL 注入 | 搜索/建议等接口注入载荷（`' OR '1'='1`、`UNION SELECT`、`DROP TABLE`）均无害，数据库完好；动态 ORDER BY/列名均为 switch 白名单 |
| 凭据保护 | TMDB/AniDB 凭据用 DataProtection 加密存储；配置导出 `Export()` 排除凭据字段，导入 `ImportAsync` 跳过凭据 |
| 敏感信息 | 未处理异常统一返回 `E-INDEX` 通用错误，不泄露堆栈/路径；错误响应仅含 traceId |
| 路径安全 | `PathUtil` 拒绝 `..` 段、提供重解析点检测；整理模板段有非法字符/保留名清洗 |
| CORS | 未配置跨源放行，默认同源；无文件上传端点，攻击面小 |
| 依赖 | 后端仅 `Microsoft.Data.Sqlite` / `Microsoft.Extensions.Hosting.WindowsServices` 两个包；前端 Vue 3 / Pinia / Vite 均为主流版本，未发现已知高危版本 |
| 部署脚本 | 6 个脚本自动提权、服务启停有状态校验，卸载脚本清理注册表残留 |

---

## 四、修复优先级建议

| 顺序 | 问题 | 动作 | 归属 |
|---|---|---|---|
| 1 | SEC-001 | 恢复接口路径白名单 + SQLite 文件头校验 | 源码修复，随下次打包发布 |
| 2 | SEC-002 | 确认所有生产机已改默认口令；后续版本实现强制首登改密 | 部署核查 + 后续版本 |
| 3 | SEC-003 | 登录失败限速、失败审计 | 源码修复，随下次打包发布 |
| 4 | SEC-004 / SEC-005 | 补授权；健康探测改用 `/health/live` | 源码修复，随下次打包发布 |
| 5 | SEC-006 | 反向代理 HTTPS、缩短会话有效期 | 部署配置 |

> 按项目既有约定：缺陷修复**只改源码、随下次明确打包统一发布**，不对在用生产服务做热修复；本次检测仅出具报告，**未修改任何代码、未升版本、未重打 zip**。

---

## 五、检测方法与局限

- 采用"静态审计 + 隔离动态验证"组合；动态验证使用全新空库，未加载生产业务数据，因此**未覆盖**针对真实业务数据量的性能型攻击（如慢查询 DoS）与真实凭据的口令强度审计。
- 未进行源码级模糊测试（fuzzing）、依赖 SBOM 深度漏洞扫描（如 `dotnet list package --vulnerable` 在线源核对）与浏览器端 XSS 动态验证；前端 Vue 默认转义，静态审计未发现 `v-html` 滥用，XSS 风险低。
- 网络层（防火墙、反向代理、主机加固）不在本项目代码范围内，相关建议以部署配置形式给出。
- 本报告为单次时点检测，建议在每次大版本发布后复检。

— 报告结束 —
