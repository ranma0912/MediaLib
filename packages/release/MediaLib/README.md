# MediaLib 媒体文件管理工具（B/S 收缩版实现）

依据 `媒体文件管理工具_软件需求规格说明书_V20_BS收缩版.docx`（SRS）与 `媒体文件管理工具_项目详细设计说明书_V10.docx`（SDD）落地的可运行工程。前后端一体化交付：.NET 10 ASP.NET Core 静态托管 Vue 3 SPA，SQLite + FTS5 做元数据和全文索引。

## 1. 技术栈与目录

| 层 | 实现 | 目录 |
| --- | --- | --- |
| 后端 | .NET 10 / ASP.NET Core Minimal API、SignalR、Cookie 认证、R1~R4 角色矩阵 | `src/MediaLib/` |
| 数据 | SQLite（Microsoft.Data.Sqlite 10）、WAL、FTS5、库内配置与审计 | `src/MediaLib/Data/`、`src/MediaLib/app_data/` |
| 服务 | 扫描、文件名解析、TMDB/AniDB 匹配、档案入库、预演、执行/撤销、任务队列、监控、运维 | `src/MediaLib/Services/` |
| 前端 | Vue 3 + TypeScript + Vite + vue-router + Pinia + SignalR 客户端 | `web/src/` |
| 静态产物 | 前端 `npm run build` 输出复制到后端 `wwwroot/`，单端口 5080 访问 | `src/MediaLib/wwwroot/` |
| 演示数据 | 3 个测试媒体文件与整理目标目录（仅用于冒烟，非产品数据） | `test-data/` |

## 2. 环境准备与启动

本机已安装 .NET 10 SDK 到用户目录 `~/.dotnet`（未改系统目录）；Node/npm 已就绪。

```bash
# 后端（含已构建前端产物），默认 http://0.0.0.0:5080（本机可用 localhost，局域网用 IP）
cd MediaLib
./start.bat          # Windows 双击亦可；内部使用 %USERPROFILE%\.dotnet\dotnet.exe

# 手动命令
"$USERPROFILE/.dotnet/dotnet" run --project src/MediaLib/MediaLib.csproj --no-launch-profile

# 修改前端后重新构建并同步到后端
cd web && npm install && npm run build
cd .. && cp -r web/dist/. src/MediaLib/wwwroot/

# 前端独立开发模式（Vite 5173，代理 /api、/hubs、/health 到 5080）
cd web && npm run dev
```

### 端口约定

- **打包发布 / 正式部署**：默认监听 `http://0.0.0.0:5080`，由 `src/MediaLib/appsettings.json` 的 `Kestrel:Endpoints:Http:Url` 决定；发布包内配置保持该值，不改为测试端口。
- **发布前调试 / 隔离冒烟 / 诊断复现**：统一使用 `8050`，通过启动参数覆盖，不改包内配置：

  ```bash
  "$USERPROFILE/.dotnet/dotnet" MediaLib.dll --Kestrel:Endpoints:Http:Url=http://127.0.0.1:8050
  ```

  避免与在用生产实例的 5080 冲突；不再临时挑选 5097、5099 等端口，测试结束确认 8050 已释放。
- 前端 Vite 独立开发模式（5173/5180）代理目标仍按 `web/vite.config.ts` 指向本机后端；若与发布前 8050 实例联调，按需临时调整代理目标。

首次启动自动建库、种子化全部配置项与管理员账号：

- 初始登录：首次启动自动生成随机管理员密码（角色 R4），口令写入应用目录下 `app_data/initial-admin-credential.txt`；登录页只提示该文件路径、不显示口令，首次登录后必须修改密码。未改密前若凭据文件丢失，重启服务会自动轮换口令并重建该文件。
- 数据库：`src/MediaLib/app_data/medialib.db`；DataProtection 密钥：`app_data/keys/`；备份：`app_data/backups/`。
- 运行日志：`app_data/logs/medialib-yyyyMMdd.log`（Debug 级、纯文本、按自然日自动分割，路径与级别分别由 `appsettings.json` 的 `MediaLib:LogDirectory`、`MediaLib:FileLogLevel` 配置；控制台输出级别不受影响）。
- 健康检查：`/health/live`（匿名，仅返回 OK，供容器/代理探测）；前端任意路由回退到 `index.html`。
- 以 Windows 服务运行：设置环境变量 `MEDIALIB_AS_SERVICE=true` 后使用服务宿主安装。

关键配置项（管理页「配置」或 `PUT /api/config`，键名形如 `scan.roots`）：

- `scan.roots`：扫描根 JSON 数组；`scan.extWhitelist` / `scan.excludePatterns`
- `strategy.targetRoot`：整理目标根；`strategy.default`：`HardLink|Copy|Move`
- `template.movie` / `template.series`：命名模板（支持 `{title} {year} {season} {episode} {episode_title} {ext}` 等）
- `tmdb.credential`（Bearer，凭据加密落库）/ `tmdb.apiKey`；`anidb.udpCredential`
- `watch.enabled`、`watch.debounceMs`、`watch.stableSamples`
- `parse.rules`：源文件名解析规则，**每行一条 .NET 正则**，按配置顺序依次尝试，首个提取出有效片名的规则生效；`#` 开头为注释。必须包含 `(?<title>...)`，可选 `(?<season>...)`、`(?<episode>...)`、`(?<year>...)`、`(?<tags>...)`；全部规则未命中时回退到内置解析。旧版 JSON 数组会在首次启动时自动迁移为多行文本。管理页「模板、解析与整理策略」在规则框下方提供书写规范与可追加范本，并提供解析预览（`POST /api/parse/test`）。保存时按 .NET 正则逐条校验，语法错误或缺少 `title` 捕获组会定位到具体行并阻止写库（`POST /api/config/validate-parse-rules`）。
- `parse.ignoreRules`：文件名忽略 / 替换规则，**每行一条**，在解析前按顺序作用于文件名（不含扩展名），上一条的结果传给下一条。字面模式 `关键字 => 替换词`（不区分大小写；省略 `=>` 即删除该关键字）；正则模式 `re:正则 => 替换词`（支持 `$1` / `${name}` 捕获组引用）。`#` 开头为注释，替换词为空表示删除；每条规则最多一个 `=>`，关键字与替换词各不超过 200 字符。保存时逐条校验，无效规则定位到具体行并阻止写库（`POST /api/config/validate-ignore-rules`）；解析预览会同时显示预处理后的文件名（`POST /api/parse/test`）。
- 标记为“需重启”的配置在服务重新启动后自动确认生效并清除提示，审计记录动作为“配置重启生效”。

## 3. 已实现功能（对应 SRS 功能编号）

| 编号 | 功能 | 落地位置 |
| --- | --- | --- |
| FR-01 | 扫描根配置、增量/全量扫描、排除规则、扩展名白名单、缺失标记 | `ScanService`、`PathUtil`、`FileSystemOps` |
| FR-02 | 文件名解析：标题/年份/季集/技术标签/候选标题 | `ParserService` |
| FR-03 | TMDB v3 检索/详情/剧集、Bearer/Key、缓存与限流退避 | `TmdbClient` |
| FR-04 | AniDB UDP/HTTP、title dump、缓存与本地端口配置 | `AnidbClient` |
| FR-05 | 双来源候选、字段级合并、人工确认/编辑/忽略 | `MatchService`、`CatalogService` |
| FR-06 | 作品/剧集/人员/角色入库，FTS5 bigram 聚合索引 | `CatalogService`、`SearchService` |
| FR-07 | 命名模板渲染、非法字符/保留名/长路径清理、冲突·卷·空间·链接数校验 | `PlanService`、`PathUtil` |
| FR-08 | HardLink / Copy / Move + 回退链，批次执行、失败隔离、逆操作撤销 | `FileSystemOps`、`ReorganizeService` |
| FR-09 | 全文检索（标题/文件名/简介/剧集/演员）、筛选、排序、导出、联想 | `SearchService`、`/api/search*` |
| FR-12 | 队列、并发控制、进度、重试/取消/暂停/恢复、SignalR 推送 | `TaskQueue`、`ProgressHub` |
| FR-13 | FileSystemWatcher 监控池、防抖、稳定判定、自触发抑制、补漏 | `WatchService` |
| FR-15 | 配置落库+版本/热加载、备份恢复、FTS 修复、日志、审计、健康检查 | `ConfigService`、`MaintenanceService` |
| P-01~P-20 | 管理端页面：仪表盘/检索/文件/作品/匹配/预演/批次/任务/监控/日志/配置/审计/关于 | `web/src/views`、`App.vue`、`router` |

角色权限矩阵在 `Auth/AuthService.cs`，R1~R4 分级；首次启动创建随机口令的 `admin`（R4）并强制首次改密，详见安装部署手册。

## 4. 冒烟验证记录（已完成）

使用 `test-data/media` 下 3 个伪造媒体文件跑通：

1. 登录 `/api/auth/login`、仪表盘、配置接口、健康检查 → 通过。
2. 全量扫描 → 3 个文件入库；增量扫描与缺失标记逻辑已实现。
3. 匹配候选、人工确认 → 作品入库、FTS 索引写入、`match_state=Confirmed`。
4. 预演 → 生成目标路径，硬链接同卷校验通过；确认后批次执行 → 3 个目标硬链接生成。
5. 全文检索 `进击`/`星际`/`巨人` → 命中并高亮。
6. 批次撤销 → 硬链接目标被删除，源文件和数据库路径恢复。
7. SignalR 协商、备份、FTS 重建/修复、配置导出、审计日志 → 通过。

测试过程中修复的问题：扫描写事务内跨连接读取导致 SQLite 锁等待、`last_insert_rowid()` 跨连接取值错误、匹配确认未写 `match_records.work_id`、批次快照反序列化大小写不匹配、硬链接/复制撤销条件误判。

## 5. 约束与后续可完善项

- 本实现为 BS 收缩版：不播放媒体、不改写媒体文件内容/容器元数据、无本地客户端与代理；符合文档中的 TMDB 声明要求。
- 全文检索使用应用层 bigram 拆分（中日韩二元组 + 拉丁整词）写入 FTS5，查询侧使用同一策略；超长文本截断 200 token。
- SQLite 适合单机部署；并发队列为进程内队列，重启后未完成任务需通过扫描/对账补偿。
- TMDB / AniDB 未配置凭据时返回空候选，不影响本地扫描与手工整理；配置凭据后可获取在线元数据。
- `test-data` 与数据库中的 `mock-*` 候选是冒烟测试样本，正式使用前请删除 `test-data` 并清空 `app_data/medialib.db`（停止服务后）重新初始化。
- 监控页 `watch/suppressed` 为占位接口；SignalR 进度已连通，前端部分页面使用简化表格样式，视觉可再打磨。

## 6. 版本发布说明（Release Notes）

仅在用户明确要求打包时才递增版本、生成对应版本的发布说明并重打 zip；日常改动不自动升版本。索引见 `docs/release-notes/README.md`：

- 当前版本：`docs/release-notes/V1.0.42.txt`
- 历史版本：`docs/release-notes/V1.0.0.txt`、`docs/release-notes/V1.0.3.txt`、`docs/release-notes/V1.0.4.txt`、`docs/release-notes/V1.0.5.txt`、`docs/release-notes/V1.0.6.txt`、`docs/release-notes/V1.0.7.txt`、`docs/release-notes/V1.0.8.txt`、`docs/release-notes/V1.0.9.txt`、`docs/release-notes/V1.0.10.txt`、`docs/release-notes/V1.0.11.txt`、`docs/release-notes/V1.0.12.txt`、`docs/release-notes/V1.0.13.txt`、`docs/release-notes/V1.0.14.txt`、`docs/release-notes/V1.0.15.txt`、`docs/release-notes/V1.0.16.txt`、`docs/release-notes/V1.0.17.txt`、`docs/release-notes/V1.0.18.txt`、`docs/release-notes/V1.0.19.txt`、`docs/release-notes/V1.0.20.txt`、`docs/release-notes/V1.0.21.txt`、`docs/release-notes/V1.0.22.txt`、`docs/release-notes/V1.0.23.txt`、`docs/release-notes/V1.0.24.txt`、`docs/release-notes/V1.0.25.txt`、`docs/release-notes/V1.0.26.txt`、`docs/release-notes/V1.0.27.txt`、`docs/release-notes/V1.0.28.txt`、`docs/release-notes/V1.0.29.txt`、`docs/release-notes/V1.0.30.txt`、`docs/release-notes/V1.0.31.txt`、`docs/release-notes/V1.0.32.txt`、`docs/release-notes/V1.0.33.txt`、`docs/release-notes/V1.0.34.txt`、`docs/release-notes/V1.0.35.txt`、`docs/release-notes/V1.0.36.txt`、`docs/release-notes/V1.0.37.txt`、`docs/release-notes/V1.0.38.txt`、`docs/release-notes/V1.0.39.txt`、`docs/release-notes/V1.0.40.txt`、`docs/release-notes/V1.0.41.txt`
- 编写模板：`docs/release-notes/TEMPLATE.txt`

规则：一个版本一个文本，文件名与 `VERSION.txt` 中的版本号严格一致；说明随发布包与源码包一起分发，旧版本说明不覆盖不删除。
交付 zip 文件名同样带版本号，如 `MediaLib-发布包-V1.0.42.zip`、`MediaLib-源码包-V1.0.42.zip`。

## 7. 开源许可协议（License）

本项目采用 GNU General Public License version 3（GPL-3.0）开源。任何再分发、修改或衍生作品均须遵守该许可证。

- 项目许可文本：[LICENSE](LICENSE)
- 署名与权利主体说明：[NOTICE](NOTICE)
- 英文原文为准，中文译文仅供参考；如两者有歧义或冲突，以英文原文为准。
- 官方英文原文：https://www.gnu.org/licenses/gpl-3.0.html
- 中文参考译文来源：开放原子开源基金会整理的简体中文译文（非官方译本）。
