# 扣扣米原图检索器（macOS 版）Bug 总台账

> 本文件是项目的独立 Bug 与坑点台账（公开仓库，严禁写入个人 QQ 号、群号、群名、昵称或本机用户名）。
> 每次发现新 bug、修完 bug 或实机验收推翻旧结论时，必须同步更新这里的**现状**与**方案**；新会话开工前必须先核对本文件，避免重复踩坑或基于过时结论误判。

---

## 现状总览

| 编号 | 模块 | 问题摘要 | 当前状态 | 关键提交 / 说明 |
|---|---|---|---|---|
| `BUG-18` | QCE 桥接 | 未判空 JSON `null` 元素字段，导致回复/转发（历史占比约 21%）丢失 | ✅ 已解决 | `40c1643` + `54e96d1`（双号全量实机闭合：小号 `f+q=21,166` / `7.1%`、主号 `f+q=125,847` / `18.2%`） |
| `BUG-19` | QCE 桥接 | 群拉取分页仅 `250`（原生 `500`）且短连接重建，遇空洞大群偏慢 | ✅ 已解决 | `40c1643` + `54e96d1`（分页 `500` + HTTP/1.1 Keep-Alive + 窗口截断重洗，主号 18 批 `1,617,543` 条耗时 `1,325.24 s`） |
| `BUG-20` | SQLite / 重洗 | 批量重洗期间轮询触发百万级 SQLite 全量重索引 | ✅ 已解决 | `40c1643`（`_macDeferSourceSqliteSync`，实机每 6 群批次严格仅 `1` 次 SQLite 重索引） |
| `BUG-21` | QCE 桥接 | 好友私聊遇 `max_cnt` / `-2` 降级 HTTP 后停在 90 天空窗 | ⏭️ 已按决策放弃 | 用户决定放弃好友同步，双号保持 `include_friends: false` 仅跑群聊 |
| `BUG-22` | SQLite 升级 | `v1.44` 升级后已有旧缓存库缺 `ph_ver`/`prm_state` 列导致查库 500 空白 | ✅ 已解决 | 把 `EnsureSchemaV2PlaceholderColumnsLocked` 移出早退分支并补旧库升级回归测试 |
| `BUG-23` | 右侧栏信息排版 | `#sideMeta` 右侧定位按钮继承绝对定位且输出文字名，与「目录：Thumb 缩略图」重影 | ✅ 已解决 | 左列补「文件」标签、正文 `.meta-body` 独立块换行、右侧改紧凑文件夹图标（Chrome 几何回归防重） |
| `BUG-24` | macOS 导入到 Takoma | AppleScript 在 Chrome `tell` 块误把 `tab` 解析为类名，且缺少浏览器 PWA 应用优先切换 | ✅ 已解决 | 改 `"focused\|"` + 补充 `NSAppleEventsUsageDescription`，新增运行/已装 PWA（Chromium XML 与 Safari bplist）优先直切与按生图 URL 精准过滤 |
| `BUG-25` | macOS 自动粘贴与元数据 | macOS 点导入只切窗口不自动按 `⌘V`、提示条被盖住，且 JPG/WebP 转剪贴板丢 AI 参数 | ✅ 已解决 | 新增 `DesktopBridge` 实时前台核验、`⌘V` 自动粘贴、顶部无焦点浮层兜底与辅助功能设置直达，复用 `BuildMetadataPng` 保留非 PNG 参数 |
| `BUG-26` | 容器图剪贴板粘贴 | QQ 容器图写原路径到剪贴板，浏览器无容器权限且优先读路径，致 `⌘V` 静默无反应 | ✅ 已解决 | `DesktopIntegration` 对 `Library/Containers` 等受保护路径先无损原子暂存到 `drop_cache/copy` 再写入剪贴板并保留最晚 24 份（含合成锁定目录回归） |
| `ENV-01` | macOS 系统 / 存储 | 重签掉 TCC 权限；外置稀疏镜像随机 I/O 拖慢扫图与拷贝 | ⚠️ TCC 机制 / ✅ 已迁原生 APFS | 需重开关 TCC；已迁移至 `disk7s2` 原生 APFS（`182k` 遍历 `3.34 s` / 读 `686.1 MB/s` / 启动对账 `2.3 s`） |
| `ENV-02` | NapCat 运行时 | 原版 `napcat.mjs` 注册登录监听过晚导致卡死无快速登录 | ✅ 本机已热修 | 升级外部 QCE 包时需复查 `.bak-pre-racefix` |
| `ENV-03` | QQ 服务端 | 含大量撤回空洞的 20–40 万级大群需逐页向腾讯补拉，网络往返受限 | ⚠️ QQ 底层限制 | 提至 `500`/页约快 2 倍，极端大群仍需分批 |
| `BUG-01` | 图库筛选 / 索引 | `ai_only` 毁掉小番茄/动图/以图搜图且 `SimGlobal` 自相矛盾 | ✅ 已解决 | `866d3c9`, `cdb903f`（SQLite v2 方案 A） |
| `BUG-02` | 后台对账 | 扫描瞬间文件被 QQ 清理导致 `FileNotFoundException` 崩溃 | ✅ 已解决 | `bb2e183`（安全跳过瞬删与无权限） |
| `BUG-03` | 实时监听 | 每收图重读约 165 MB 档案、非图片删改误全扫、撤销移动竞态 | ✅ 已解决 | `d2d13d4`, `4dd899b`（实测 1.13 秒上屏） |
| `BUG-04` | 后台对账 | 18.5 万文件对账约 94.6 秒及旧 JSONL 缓存复活隐患 | ✅ 已解决 | `bb2e183`, `d2d13d4`（实测见 `BUG-06`） |
| `BUG-05` | 元数据解析 | 外置稀疏镜像下 PNG 多 `IDAT` 块 4 KB 随机寻道致初扫 20.8 分钟 | ✅ 已解决 | `20d2d68`（256 KB 顺序读，冷读提速 43.6×） |
| `BUG-06` | 后台对账 / 遍历 | 授全盘权限后 19.2 万文件稳态对账仍耗 172.4 秒（vnode 挤爆） | ✅ 已解决 | `8fbe71b`（单遍 BFS + 月快照，稳态 **0.8 秒**；迁 APFS 后 `2.3 秒`） |
| `BUG-07` | 目录扫描 / 多号 | 漏扫 `nt_data/File`/`dataline`、非 MD5 文件断档、缺自选多 QQ | ✅ 已解决 | `b229883`（补齐扫描与 `qq_all`/`qq_multi`） |
| `BUG-08` | QCE 媒体防线 | 下载聊天图片致 `resources/` 暴涨、`resources.jsonl` 达 306.5 MB | ✅ 已解决 | `a74e6a2`, `4ca6c50`（严守 `0 B` / 稳控 5.0–8.5 MB） |
| `BUG-09` | QCE 导出解析 | 超 25 MB 缩进 JSON 跌落正则抓取导致 `time=0` 与归属错乱 | ✅ 已解决 | `8586544`（真流式解析 + 严格报错） |
| `BUG-10` | 来源归属 | 回复/转发顶层 `resources` 抢占原发图人归属 | ✅ 已解决 | `8586544`（结构化事件模型 `'d'<'f'<'q'`） |
| `BUG-11` | QCE 双号 / 状态 | 双号串表、假标完结锁死补拉、限流锁 1 天、半自动越权、残留进程 | ✅ 已解决 | `4ca6c50`, `ab0da8f`, `b5f08a4` |
| `BUG-12` | QCE 直拉 / 重洗 | 软件无序直拉与事务重洗、多群重洗每群重算一次 `qq_map.json` | ✅ 已解决 | `702cecd`, `20d2d68`（桥接直拉 + 延后单次重建） |
| `BUG-13` | 时间线 | 跨月落盘倒跳 30 天与「时间 / 首发」自相矛盾 | ✅ 已解决 | `f1cca58`（跨月截断 + 同源标注） |
| `BUG-14` | 前端界面 / 拖拽 | 重开串筛选、`#sideImg` 拖不出、安静群误报警、退筛选丢位置 | ✅ 已解决 | `3834d30`, `4ca6c50`（浏览器全过） |
| `BUG-15` | 隐私合规 | 公开 GitHub 仓库 Issue 曾包含个人 QQ 与群信息 | ✅ 已解决 | 2026-12-06 永久删清并设 Diff 零隐私门禁 |
| `BUG-16` | 编码 / 兼容 | JSON BOM 剥离缺口、8 文件 EOL 漂移、12 位号、C# 6+ 语法混入 | ✅ 已解决 | `a0f1d6e`, `61a83e5`, `8586544`, `315a44c` |
| `BUG-17` | 宿主与测试 | 托盘启动竞态、代理拦拖拽、空目录崩溃、测试留弹窗与时序竞态 | ✅ 已解决 | `95c15bf`, `8f9e2b6`, `5a000c9`, `20d2d68` |

---

## v2.0 审计回归修复（2026-12-23）

八项审计问题均补充了先失败、修复后通过的合成回归测试。

| 审计编号 | 修复与防回归场景 |
|---|---|
| A1 | 同卷和跨卷移动检查每次独占回滚结果。原名被占用时保留暂存文件，以 failed 和 recovery_path 报告 rollback_failed。测试核对暂存 A 与原位 B 的内容。 |
| A2 | 八个手机写入入口共用读写同步边界，覆盖最终认证与提交。撤销设备和关闭访问持写锁，桌面请求直接处理。暂停请求后完成撤销，测试核对 401、配置和星标文件零新增写入。 |
| A3 | 回收站恢复仅在明确确认暂存条目不存在后继续处理原路径。权限、属主和非 0700 目录错误保留阶段与 staging_path。测试恢复权限后重启完成清理。 |
| A4 | purging、staged 阶段事务使用 synchronous=FULL，提交后尝试无等待 FULL checkpoint，finally 恢复 NORMAL。测试读取同连接值，核对 2→1。 |
| A5 | 翻看队列从已验证文件句柄读取头部和复制内容，硬链接后再次核对文件身份。大批次使用受限句柄分块。测试单张和 70 张在最终检查后换入相同大小及时间的 B，队列仍保留 A。 |
| A7 | 按图库和投影版本缓存非 ASCII 模型检测。存在 Unicode 模型时放宽 SQL 候选，再由 .NET 精确过滤。测试 Kelvin 符号模型命中 k 和 kmodel。 |
| A8 | 小番茄来源启用恢复模型选项。真实混淆图完成第二层元数据恢复后，在浏览器中检查模型下拉可用且包含恢复模型。旧浏览器断言同步更新。 |
| A9 | 复制和移动先检查整个目标清单，再创建目标目录。测试源身份漂移返回 409，原本不存在的目标目录保持不存在。 |

专项验收已通过 v2_batch_manifest、v2_lan_mobile、v2_trash、v2_query_and_ph、v2_ui。完整 ./scripts/verify-macos.sh 通过 25 个套件，覆盖 95/95 HTTP 路由（94 项成功、1 项为 macOS 预期拒绝），最终检查为 0 个遗留宿主、后端或原生桥接进程。Release 包检查涵盖键盘响应、原生粘贴板、真实窗口、内嵌页面和退出日志，0 条 [ERROR]。

Parallels Windows 11 实机通过 build.ps1 -BuildOnly -NoPause 编译主程序与安装包，并在隔离 Windows 临时目录运行 /、/m、健康接口、配置 PID 和优雅退出检查，运行日志 0 条 [ERROR]。测试目录已清理，虚拟机已恢复挂起。生产包位于 dist/Kokomi-AI-Image-Finder.app，codesign --verify --deep --strict 和 tests/app.py --release 通过。钥匙串中没有有效签名证书，本次为已验证的 ad-hoc 签名。安装版 /Applications/Kokomi-AI-Image-Finder.app 未改动。

## v2.0 界面合并

- 旧版每个图库都可能保存 `all`、`ai` 等来源，无法从这些值判断它曾是默认值还是手动选择。升级按原值还原，只有缺少记录的图库才使用「有元数据」。
- 批量确认后的图片可能已变化。桌面版复制、移动、翻看和删除携带确认时的目标清单，遇到冲突时提示刷新并重新确认。回收站会显示离线、文件不符和数据无法读取的状态。
- 网格继续延迟加载屏幕外的缩略图。回位测试会主动加载当前页缩略图，再检查模型和 QQ 等筛选解除后的页码、选中项及位置。点击卡片模型名也可直接按模型筛选。
- 大库从 v1.44 升级时，同提示词回填需要按代表文件更新每个图库的记录。缺索引会为每张有元数据的图片反复扫整张索引表。v2 数据库为代表文件、图库内代表路径和小番茄来源路径补齐索引，同时让旧元数据查询使用已有的局部索引。

## v2.0 打包后修复（2026-12-23）

### `BUG-23` — 右侧信息栏 `#sideMeta` 定位按钮与「目录」文本重叠（✅ 已解决）
- **原因**：`web/index.html` 中 `#sideMeta` 使用 `.info-box .src-line`（左侧留空 `58px`、右侧留空 `24px`），但未放 `.src-k` 标签、多行 `\n` 直接压在行内文本盒子里，同时末尾追加的宽文本 `<a class='src-act'>Thumb</a>` 继承了 `.info-box .src-act { position: absolute; right: 0; top: 0; }`，直接压在首行「生成工具 / 目录」文字上形成重影。
- **方案**：为 `#sideMeta` 补齐 `<span class='src-k'>文件</span>` 与 `<span class='meta-body'>`（`white-space: pre-line; word-break: break-all;`），右侧定位链接统一改为 `15×15` 文件夹图标，保留全部分辨率、发送时间与路径文本；在 `tests/library-browser.mjs` 增补 Chrome `getBoundingClientRect` 防重叠几何断言。

### `BUG-24` — macOS 「打开 / 导入到 Takoma」重复开新标签且未优先切入浏览器应用（PWA）（✅ 已解决）
- **原因**：
  1. `platform/macos/MacTakoma.cs` 生成的 AppleScript 在 `tell application "<Browser>"` 作用域内拼接 `return "focused" & tab & "<Browser>"`，其中 bare keyword `tab` 被 Chromium/Safari 字典解析为 `class tab` 并强转为字面量 `"tab"`，导致真实输出为 `"focusedtabGoogle Chrome"`；C# 只认 `"focused\t"` 前缀，一律误判 `not_found` 并调用 `open <url>` 重复新开标签页、触发前端本地库恢复弹窗。
  2. 原实现仅查找浏览器标签，未发现已安装或运行中的 macOS 浏览器应用（Chromium `app_mode_loader` / Safari Web App）。
  3. 打包脚本未声明 `NSAppleEventsUsageDescription`，也缺少脚本异常细节输出与窗口未最小化/排前保护。
- **方案**：
  - 将 AppleScript 返回分隔符改为 `"focused|" & "<AppName>"`、新增 `takomaUrlTier` 分级（`/image` 优先于根路径、前台窗口与当前激活标签加权、排除管理端或无关站点）并对每窗/每标签逐级容错且输出显式 `error|...` 日志。
  - 新增 `FindBestTakomaPwaMac` 扫描并按「运行中 > 已安装、`/image` > 根路径、`staging` 优先」排序浏览器应用（支持 Chromium XML/binary plist 的 `CrAppModeShortcutURL` 与 Safari Web App 的 `com.apple.Safari.WebApp.*` + `Manifest.start_url`），通过无 URL 参数 `open -a <bundle>` 直切或拉起应用、失败时自动回退浏览器标签搜索，并在测试模式受 `KOKOMI_TEST_TAKOMA_APP_DIRS` 隔离。
  - 在 `scripts/build-macos.sh` `Info.plist` 写入 `NSAppleEventsUsageDescription` 并在 `tests/app.py` 校验，在 `tests/v2_adapters_qce.py` 补全 `osacompile`、真实 `tell application "Google Chrome"` 字符串拼接及多场景 PWA 合成回归。

### `BUG-25` — macOS 「导入到 Takoma」未自动执行粘贴、提示条易被遮挡且非 PNG 图片剪贴板丢参数（✅ 已解决）
- **原因**：
  1. 原 macOS 适配只把图片写入剪贴板并切换焦点到 Takoma，页内 Toast 提示刚弹出就被切到前台的 Takoma 窗口盖住，用户误以为没有执行导入。
  2. 带 AI 参数的 JPEG/WebP 等非 PNG 图片走 `ConvertImageToPng` 直接重编码像素为剪贴板 PNG，丢失了原图 EXIF/XMP/UserComment 里的生成参数。
- **方案**：
  - 在 `platform/macos/DesktopBridge.swift` 新增 `accessibility-status`、`paste-to-app` 与顶部无焦点提示条 `hud`：通过系统级 `AXUIElementCreateSystemWide()` + `RunLoop` 步进轮询确认真实前台窗口已切到目标 PWA/浏览器及页面标题就绪（新开窗口等待标题含 `Takoma`/`Image Generation` 并留出挂载缓冲），再次核对剪贴板 `changeCount` 未被篡改后用 `.privateState` 发送 `⌘V`。
  - 当系统未授予辅助功能权限时：每轮会话最多由系统官方弹窗引导一次，之后弹出不抢焦点的顶部悬浮提示条并在检索器 Toast 提供「打开辅助功能设置」（`POST /api/open_accessibility_settings`）直达系统设置。
  - 在 `platform/macos/DesktopIntegration.cs` 复用 `BuildMetadataPng` 为带参数的非 PNG 图片生成含完整 `tEXt` 元数据的 PNG 写入剪贴板（导入到 Takoma 时同步写出临时 `*_with_meta.png` 作 `.fileURL`；常规复制保留原 `.jpg`/`.webp` 文件路径）。并在 `tests/v2_adapters_qce.py` 与 `tests/contracts.py` 补全实机二进制辅助功能状态检查、各粘贴分支及 JPEG EXIF 参数往返回归。

### `BUG-26` — QQ 容器目录图片写进剪贴板后在 Takoma / 浏览器按 `⌘V` 无反应（✅ 已解决）
- **原因**：Chromium/Safari 在 macOS 剪贴板同时看到文件引用（`public.file-url` / `NSFilenamesPboardType`）和位图图像时，会刻意忽略 PNG 图像只读取磁盘文件。而 QQ 图片位于系统容器目录，普通浏览器不具备完全磁盘访问权限导致读取失败，前端在读取粘贴文件报错后静默无提示。
- **方案**：在 `platform/macos/DesktopIntegration.cs` 新增 `RequiresMacClipboardStaging` 与 `StageMacClipboardBytes`：凡路径位于 `Library/Containers`、`Library/Group Containers`、`Library/Mail`、`Library/Messages`、`Library/Safari` 下的文件，在写入剪贴板时先原子暂存一份无容器权限限制的字节级副本到应用自身 `drop_cache/copy/<id>/` 并按最近使用清理（保留最新 24 份）；非受保护目录仍保持零多余拷贝。并在 `tests/v2_adapters_qce.py` 通过 `KOKOMI_TEST_TCC_PROTECTED_ROOT` + `chmod 000` 验证无原目录读权限时仍能完整粘贴与保留 NovelAI 参数。

## 一、QCE 桥接、重洗与双号实机验收闭环（2026-12-07）

### `BUG-18` — QCE 桥接把 NTQQ 返回的 `null` 字段当成有效元素，静默跳过回复与转发（✅ 已解决）
- **原因**：NTQQ 原始消息体里，每个元素对象都会把未使用的字段显式设为 `null`（例如回复或转发元素里也带 `"picElement": null, "fileElement": null, "multiForwardMsgElement": null`）。`platform/macos/QceBridge.cs`（原第 `768`、`814` 行）只用了 `TryGetProperty(..., out _)` 判断键名是否存在、没检查值是不是 JSON 对象，导致回复（`q`）和转发（`f`）分支永远走不到，普通文本元素还会白白尝试展开空转发。
- **为什么之前没抓到**：合成测试消息没模拟真实 NTQQ 的全字段 `null` 结构；早期真机只检查了增量条数，没按 `d` / `f` / `q` 分类核对。
- **解决方案**：已在 `40c1643` 改用 `ValueKind == JsonValueKind.Object` 严格判别，并在 `tests/qce.py` 补全先红后绿回归测试；随 `54e96d1` 部署至安装版后完成双号实机全量重洗闭环：
  - **小号（Phase 3A，`54e96d1`）**：15 个在线配置群（`14` 个健康群 + `1` 个 NTQQ 永久归档群 `result=-2`），规范 11 列达 **`297,421`** 行（`d=276,255`、`f=14,654` [`4.9%`]、`q=6,512` [`2.2%`]、`f+q=21,166` [`7.1%`]），`0` 次桥接掉线；8 月前旧记录（`pre_aug`）100% 保留并由本修复新恢复 **`+452`** 条 8 月前转发/引用记录；安静群重洗 `changed_rows=0` 严格幂等，日志 `0` 条 `[ERROR]`。
  - **主号（Phase 3B，`54e96d1`）**：60 个配置群（`55` 个健康群 + `5` 个永久归档/非群成员群 `result=-2` / `2004010`），18/18 批（`1,617,543` 条消息，耗时 `1,325.24 s` / `22.1 分钟`）写出规范 11 列 **`691,975`** 行（`d=566,128`、`f=30,217`、`q=95,630`、`f+q=125,847` [`18.2%`]）；`pre_aug` 零真实丢失（`3,258` 条 7 列记录升级为 `3,256` 条规范 `d/f/q` 与窗口尾行 + `2` 条去重）；安静群复跑 `changed_rows=0` 严格幂等；日志新增 `+1,532` 行且 `0` 条 `[ERROR]`。
  - **双号联合总归档**：规范 11 列总计 **`989,396`** 行（其中 `f+q = 147,013`），主号群组内 `legacy_post_aug = 0`，`unmatched_ai_count` 降至 **`1,564`**（自 `1,578` 降至 `1,566` 再降至 `1,564`），图库 `total = 192,389`、去重逻辑图 `stats.all = 64,736`，`$HOME/.qq-chat-exporter/resources` 严守 `0` 文件 / `0 B`。

### `BUG-19` — QCE 桥接分页只有 `250` 条且不复用 TCP 连接，拉取大群偏慢（✅ 已解决）
- **原因**：原 QCE 服务端（`qce-server`）每次通过桥接请求 `500` 条消息；我们的 `platform/macos/QceBridge.cs` 默认值写死成 `250`（分页请求数直接翻倍），且 `SendBridgeRawRequest` 显式关闭了 `KeepAlive = false`，每页都在本地端口新建一次 TCP 短连接。
- **为什么之前没抓到**：此前真机重洗只抽测了 3 个几千条消息的小群（共 1.7 万条），未暴露到 20–40 万级大群上。
- **解决方案**：已在 `40c1643` 将 `DefaultBridgePageSize` 提至 `500` 并改为静态 `BridgeHttpClient`（`HttpClient` HTTP/1.1 Keep-Alive 复用）；同时于 `54e96d1` 在 `src/HttpServer.cs`、`src/QceControl.cs` 与 `web/index.html` 补齐按起始时间戳（`recleanse_start`，如 `2026-08-01`）或天数（`recleanse_days` / `use_new_group_days`）截断重洗（完整保留截止点前历史行与断点状态），避免大群白拉 8 月前旧历史。
- **实机验证**：双号全量重洗跑通；主号 18 批拉取 `1,617,543` 条消息总耗时 **`1,325.24 s`（`22.1 分钟`）**，仅 B14 大群首次尝试遇 1 次偶发 `oidb.0x8bb failed: ... ReadFrame: context deadline exceeded` 瞬时超时降级，经 1 次洁净重启 QCE（耗时 `3.16 s`）重试后 `0` 桥接掉线一次完成。

### `BUG-20` — 批量多群重洗期间，后台/查询轮询反复触发百万级 SQLite 全量重索引（✅ 已解决）
- **原因**：`20d2d68` 虽将多会话重洗时的 `qq_map.json` 与 `FinalizeDeferredRecleanseRebuild` 推迟到了整批结束，但每完成一个会话就会更新磁盘上的 `image_sources.tsv`，前端或脚本轮询 `/api/scan_status` 等接口时会调用 `SqliteEnsureSourcesSyncedLocked`，每次耗时 `6.5–12.8 秒` 全表重导入 `112 万` 行来源记录（跑 22 个好友时重复触发了 `11` 次）。
- **解决方案**：已在 `40c1643` 于 `platform/macos/SqliteCache.cs` 增加批量重洗延迟标志 `_macDeferSourceSqliteSync`（`BeginMacDeferredSourceSqliteSync` / `EndMacDeferredSourceSqliteSync`），由 `src/QceControl.cs` 在 `finally` 中安全恢复并仅在 `FinalizeDeferredRecleanseRebuild` 结束时单次重建（`tests/qce.py` 模拟轮询先红后绿通过）。
- **实机验证**：小号 6 群批量重洗期间每批严格仅触发 **`1`** 次 SQLite 重索引；主号 18 批全量期间轮询正常响应、`0` 条 `[ERROR]`。

### `BUG-21` — QCE 桥接拉取好友私聊遇 `max_cnt is too large` 或空会话 `result: -2` 全线降级（⏭️ 已按决策放弃）
- **原因**：好友私聊（C2C）走的是腾讯漫游分页与本地混合返回：请求 `count = 250` 时接口会返回 `result != 0`（提示 `max_cnt is too large`），或空好友返回 `result: -2` 且附带已读出的本地 `msgList`。旧代码见到非 `0` 状态码就直接抛错降级到标准 HTTP 导出，而标准 HTTP 碰到超 90 天未聊天的私聊会停止回溯并留下不完整状态。
- **现状与处置**：用户于 2026-12-07 下午明确决定**放弃好友私聊同步**（双号配置保持仅同步群聊，`include_friends: false`、`friends: []`），故代码暂不做 C2C 特判适配，仅保留此诊断记录以备日后若重新需要好友记录时直接复用。

### `BUG-22` — `v1.44` 合入后已有 SQLite v2 旧缓存库缺 `ph_ver` / `prm_state` 列致图库空白与 `/api/query` 500（✅ 已解决）
- **原因**：`platform/macos/SqliteCache.cs` 把 `EnsureSchemaV2PlaceholderColumnsLocked(db)` 误放在 `EnsureSourceSightingColumnsLocked(db)` 末尾；凡是已升级过 `source_sighting` 新列（`msg_id` / `self_uin` / `elem_path`）的存量用户数据库，都会在提前 `return` 分支直接跳过 `ALTER TABLE file_analysis` / `ALTER TABLE library_image` 加列，致使启动加载与 `/api/facets`、`/api/query` 报 `no such column: library_image.ph_ver` / `fa.prm_state`。
- **为什么之前没抓到**：合入 `v1.44` 后的自动化测试（`test_placeholder_filter`）均从空库新建表，直接建出了完整新列，没模拟存量旧库的 `ALTER TABLE` 路径。
- **解决方案**：将 `EnsureSchemaV2PlaceholderColumnsLocked(db)` 移入 `EnsureSchemaV2TablesLocked(db)` 中紧接 `EnsureSourceSightingColumnsLocked(db)` 之后，确保任何存量 SQLite v2 库打开时无损补齐所有 `prm_*` / `ph_*` 列与索引；同时在 `tests/images.py` 新增先红后绿回归测试 `test_sqlite_v2_upgrade_adds_placeholder_columns` 验证预降级旧库无缝升级且无 `[ERROR]`。

---

## 二、系统机制、存储迁移与外部依赖记录

### `ENV-01` — 重装自签名 `.app` 掉 TCC「完全磁盘访问权限」与稀疏镜像迁入原生 APFS（⚠️ TCC 机制 / ✅ 已迁原生 APFS）
- **TCC 权限机制（易误测假快）**：
  - 每次重新编译、ad-hoc 签名并替换 `/Applications/Kokomi-AI-Image-Finder.app` 后，可执行文件 CDHash 改变，macOS 隐私授权（TCC）会自动拒绝访问 QQ 容器目录；如果没察觉就跑测速，对账会瞬间跳过 19 万文件得出失真的毫秒级数据，重授权后才会暴露真实磁盘耗时。
  - **应对约定**：软件已加防呆保护（遭遇无权限绝不误删已有 SQLite 缓存）；每次替换安装版后，必须在系统设置关闭再开启一次「完全磁盘访问权限」，并确认 `运行日志.log` 新增行内没有 `无权限` 再采信对账耗时。
- **外置存储迁入原生 APFS（2026-12-07 晚已完成切换）**：
  - **迁移方式与挂载**：已将原外置 `/Volumes/T7/QQ/QQData.sparsebundle` 全量迁移至同块移动固态硬盘的原生 APFS 宗卷 `QQData-APFS`（`disk7s2`），通过 `/etc/fstab`（`UUID=...`，`rw,nobrowse`，`owners on` / `501:20`）原生静默挂载到 `$HOME/Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ/nt_qq_<hash>/nt_data`；原 `/Volumes/T7/QQ/QQData.sparsebundle` 完整保留作只读备份未删改。
  - **拷贝方案实测发现**：传统 `hdiutil`（`diskimages-helper`）挂载稀疏镜像配合 `openrsync --extended-attributes` / `rsync` 受限于稀疏镜像随机 band 与频繁临时文件元数据操作，聚合吞吐仅约 `12.9 MB/s`（预估需约 2.5 小时）；改用 DiskImages2 只读挂载（`diskutil image attach --readOnly --nobrowse` / `diskimagesiod`）配合 4 路 Python `shutil.copy2` 分 90 个子目录分片直拷后，吞吐达到 **`345.5–400 MB/s`**（`101.34 GB` 仅耗时 **`318.6 s`**，`0` 失败），并在 `9.9 s` 内完成全目录树一致性校验（`3,852` 目录、`278,132` 文件、`118,889,689,476 B`，缺失/多余/大小差异均为 `0`）。
  - **切回后实机基准**：原生 APFS 卷下 `182,917` 个文件的 `Pic/` 目录 8 线程遍历 + `lstat` 仅 **`3.34 s`（`54,771 files/s`）**；连续读取 `200` 张 PNG 原图（`245.87 MB`）仅 **`0.36 s`（`686.1 MB/s`）**；Kokomi 安装版启动对账 **`2.3 s`**（`totalMs=2303`，`skippedDirs=69`），`0` 条 `[ERROR]`。

### `ENV-02` — 外部 NapCat `v4.18.42` 启动监听器时序竞态（✅ 本机已热修）
- **现象**：本机安装的外部 QCE 运行时里，`napcat.mjs` 先初始化并 `await getLoginList()`，再注册 `addKernelLoginListener`。如果 QQ 快速登录连网速度快于读取列表，会永久漏接 `onLoginConnected`，导致启动后一直卡死在 `WebUi User Panel Url`。
- **处置**：已在 `$HOME/Applications/NapCat-QCE-macOS-arm64-v6.4.3/napcat.mjs` 提前监听器注册顺序并留存 `.bak-pre-racefix` 备份，双号实测恢复 `2.15–3.5 秒` 免扫码上线；未来若更新外部 QCE 运行时包，须检查新版本是否已修复该竞态。

### `ENV-03` — 含密集撤回空洞的 20–40 万级超大活跃群受 QQ 网络补拉速度限制（⚠️ QQ 底层限制）
- **现象**：对照 QCE 历史日志发现，同样调用 `getMsgsBySeqAndCount(..., count=500)`，纯本地历史群每秒可拉 `3,500–8,000 条`；但含密集撤回/删除空洞、或某些特定结构的大群，NTQQ 底层每翻一页都要向腾讯服务器联网查补（单页耗时 `2–4 秒`），是 QCE 运行时内部限速而非单次导入软件本身卡死。
- **应对**：`BUG-19` 改用 `500`/页可提速约一倍，窗口截断（如按 `2026-08-01`）可避免无谓回拉旧历史；对单个 20–40 万条、需 30 分钟以上的超大活跃群，通过分批重洗或按用户确认范围处理，不在前台死等卡死。

---

## 三、已彻底解决的历史 Bug（按模块归档）

### A. 扫描、缓存与性能

- **`BUG-01` (`866d3c9`, `cdb903f`) — `ai_only` 提前剔除非 AI 图导致三大核心功能失灵且 `SimGlobal` 自相矛盾（✅ 已解决）**
  - **原因**：旧 macOS 版在 SQLite 加载、重建和监听阶段直接过滤掉 `source == "none"`，导致小番茄混淆图、GIF/WebP 动图和当前库压缩图找原图全部失效；但 `SimGlobal` 仍全量计算 18.5 万张图的感知哈希，`ai_only` 省资源的假设根本不成立。
  - **方案**：落地权威 SQLite v2 方案 A，全库统一入库、按需分页读取并对齐 `SimGlobal` 一致性（全量 64,736 张去重逻辑图正常索引与展示）。

- **`BUG-02` (`bb2e183`) — 后台对账遇到文件瞬时消失直接崩溃（✅ 已解决）**
  - **原因**：文件在目录枚举完成到解析之间被 QQ 清理，`ReconcileRootsMac` 并发循环仍读取 `FileInfo.Length`，抛出未捕获的 `FileNotFoundException` 中止整轮对账。
  - **方案**：区分真消失与无权限，瞬时消失安全跳过并记入跳过统计，全循环零未捕获崩溃。

- **`BUG-03` (`d2d13d4`, `4dd899b`) — 实时监听每次收图重读约 165 MB 硬盘、非图片误全扫与撤销移动竞态（✅ 已解决）**
  - **原因**：`LoadQqMap` 曾是零调用死代码，每来一张新图（哪怕普通表情包）都会全盘重新解析 `qq_map.json` 和 `image_sources.tsv` 并连做全堆 GC；FSEvents 删 `.tmp` 等非图片文件也触发 18 万文件全扫；撤销删除移动回原处时曾被 FSEvents 竞态丢掉。
  - **方案**：改为 SQLite 索引查归属、FSEvents 扩展名白名单路由，以及显式传入撤销恢复路径，实机验证新图落盘 **`1.13 秒`** 自动上屏。

- **`BUG-04` (`bb2e183`, `d2d13d4`) — 18.5 万文件对账约 94.6 秒及旧 JSONL 缓存复活隐患（✅ 已解决）**
  - **原因**：旧缓存表内联大字段且缺少路径/修改时间/大小覆盖索引，并多遍扫表；旧 `tiefsee_filter_cache.jsonl` 仍留在原位，一旦重建数据库会迁移回陈旧数据。
  - **方案**：补充覆盖索引与分阶段计时，旧 JSONL 迁移后改名 `.migrated` 防复活。（注：2026-12-07 中午曾记录 `35 ms` 稳态耗时，实为掉全盘权限跳过 QQ 主目录所致；授完权限后的真全盘瓶颈已由 `BUG-05`、`BUG-06` 与 `ENV-01` 原生 APFS 迁移解决。）

- **`BUG-05` (`20d2d68`) — 外置稀疏镜像下 PNG 多 `IDAT` 块 4 KB 随机寻道导致 6,900 张图片初扫耗时 20.8 分钟（✅ 已解决）**
  - **原因**：继承自上游 Windows 版的 `ReadPngTextChunksFromStream` 使用 4 KB 缓冲区，并在读取 `IDAT` 图像数据时对每个分块调用一次 `fs.Seek`（单图上百次寻道）；外置硬盘稀疏镜像（`QQData.sparsebundle`）每次小寻道退化到毫秒级，6,900 张文件图片初扫耗 **`1,247.6 秒`（20.8 分钟）**。
  - **方案**：在 `src/MetadataReader.cs` 实现 256 KB 顺序流式跳过小块（单块大于 2 MB 才 `Seek`）并放大各路读取缓冲。稀疏镜像冷读 A/B 实测 **`5,093.7 ms -> 116.8 ms`（提速 `43.6×`）**，128 块 PNG 寻道次数 **`134 -> 0`**（Windows 与 macOS 均受益，适合作为独立通用 PR 回流上游）。

- **`BUG-06` (`8fbe71b`) — 授全盘权限后 19.2 万文件稳态对账仍耗 `172.4 秒`（`kern.maxvnodes` 饱和）（✅ 已解决）**
  - **原因**：系统核心 `kern.maxvnodes`（约 24.6 万）在扫完 19.2 万文件加系统常规文件后即被完全挤满，重启时前面目录节点早已逐出内存变为纯冷读；同时原对账做两遍遍历，第一遍枚举目录竟顺手扫完了所有 18.2 万张叶子文件。
  - **方案**：改为单遍并发广度优先遍历 `EnumerateTreeSinglePassMac`，并为满足严格安全条件的往月不可变 QQ 图片叶目录（`nt_data/Pic/YYYY-MM/(Ori|Thumb)`，非当月、距修改超 24 小时、目录时间戳与 SQLite 计数一致且版本未变）建立 `dir_snapshot` 快照快速跳过。稀疏镜像下 192,307 文件首次热索引 **`66.3 秒`**，后续重启稳态对账降至 **`0.8 秒`（`817 ms`）**；迁入原生 APFS 后启动对账实测 **`2.3 秒`（`skippedDirs=69`）**，`0 [ERROR]`。

- **`BUG-07` (`b229883`) — 漏扫 `nt_data/File`/`dataline`、非 MD5 文件断档与缺自选多 QQ（✅ 已解决）**
  - **原因**：原版只扫 `nt_data/Pic`，且按“文件”发送的原图保留原文件名不匹配 32 位 MD5 正则；`qq_all` 与自定义子集也不灵活。
  - **方案**：纳入 `nt_data/File`（`6,907` 条）与 `dataline`（`52` 条）并用内容 MD5 对齐来源（实机新发现小番茄混淆图增至 `31` 张），支持动态 `qq_all` 与 `qq_multi` 子集。

---

### B. QCE 导出、双号隔离与来源归属

- **`BUG-08` (`a74e6a2`, `4ca6c50`) — QCE 下载媒体致目录暴涨、日志膨胀至 `306.5 MB`（✅ 已解决）**
  - **方案**：导出请求强制跳过媒体文件下载（实机严守 `0` 文件 / `0 B`），自动通过接口安全裁剪压缩 `resources.jsonl`（双号全量重洗后为 `8.53 MB` / `8,940,654 B`）。

- **`BUG-09` (`8586544`) — 超过 `25 MB` 多行缩进 JSON 解析失败并污染来源档案（✅ 已解决）**
  - **原因**：`prettyFormat: true` 的超 25 MB 导出走按行文本解析必然 `0` 命中，随后退回纯文本正则乱抓 QQ 号并把消息时间清零（`time=0`）。
  - **方案**：改 `prettyFormat: false` 并用 `Utf8JsonReader` 实现真流式解析（支持单文件及分段目录包），删除破坏性纯文本回退并对截断报错。

- **`BUG-10` (`8586544`) — 回复与转发消息抢占原发图人归属（✅ 已解决）**
  - **原因**：引用或转发他人图片时，QCE 把被引图片放在顶层 `resources`，软件一律记为 `'d'`，优先级高于原发图人 `'f'`/`'q'`。
  - **方案**：引入结构化消息事件抽取模型并严格区分直接发送（`d`）、转发（`f`）、回复引用（`q`）。

- **`BUG-11` (`4ca6c50`, `ab0da8f`, `b5f08a4`) — 双号配置冲突、假标完结锁死补拉与启停失控（✅ 已解决）**
  - **原因**：双号共用同一份群列表与状态表；跑完默认 30 天就错误标为 `history_complete: true` 锁死补拉；遇限流 `2004007` 把历史跨度永久锁死在 1 天；半自动按钮无视开关硬启停 QCE 关 QQ；`StopQce` 漏杀纯 `node` 进程；无头启动不回传二维码或报错只能干等 180 秒。
  - **方案**：配置与 `qce_export_state.json` v2 彻底按登录账号隔离并自动迁移旧数据；改用显式区间断点（永不虚假标完结）；新增无头启动流式反馈、`-q` 快速登录传参及 `node` 进程安全清理。

- **`BUG-12` (`702cecd`, `20d2d68`) — 软件本体缺桥接按序直拉、历史脏数据事务重洗及每群重算映射表（✅ 已解决）**
  - **方案**：在 `platform/macos/QceBridge.cs` 与 `src/SourceArchive.cs` 落地桥接直拉与作用域事务性重洗（幂等性实测 `changed_rows == 0`），并将多群重洗时的 `qq_map.json` 重算推迟到整批结尾统一执行一次。

---

### C. 时间线、UI 交互与工程卫生

- **`BUG-13` (`f1cca58`) — 时间线跨月倒跳 30 天与「时间 / 首发」自相矛盾（✅ 已解决）**
  - **方案**：QQ 跨月落盘日期只安全修正年月边界不借旧日倒跳，并将卡片显示时间与主来源「首发」严格绑定、标注 `time_source`。

- **`BUG-14` (`3834d30`, `4ca6c50`, merged `upstream v1.44`) — 桌面 UI 交互缺陷（✅ 已解决）**
  - **内容与方案**：修复单库筛选重开被全局旧键覆盖、`#sideImg` 右侧大图接通原生 `kokomiGridDrag` 拖拽桥、安静群 `skipped` 误报失败弹窗、`#btnModalBackfill` 点补拉自动先保存勾选配置、退出筛选恢复页码/滚动位置/选中项（已于 `v1.44` 合并中对齐上游 `viewMemory` + 大图拖入返回并保留 `currentLibId`/删页兜底），清理全部 Windows 残留提示文案，并将 `v1.43` 占位元数据过滤（`PlaceholderFilter` / `RunPrmIndex`）接入 macOS SQLite v2 无损增量扩展。

- **`BUG-15` (`2026-12-06`) — 公开 GitHub 仓库 Issue 隐私泄露（✅ 已解决）**
  - **方案**：2026-12-06 永久删除含个人 QQ、群号及群名的 Issue `#16`、`#19`、`#21`、`#22` 及所有历史，后续所有分支提交、日志、交接文档执行零隐私正则强扫描。

- **`BUG-16` (`a0f1d6e`, `61a83e5`, `8586544`, `315a44c`) — BOM 兼容、换行符、12 位号与 C# 5 语法兼容（✅ 已解决）**
  - **方案**：`JsonCompatibility` 全入口剥离 UTF-8 BOM、还原 8 个上游文件换行符、`PureQqRe` 支持 12 位号、`src/*.cs` 清理全部 C# 6+ 语法并通过 Roslyn `-langversion:5` net48 编译检查。

- **`BUG-17` (`95c15bf`, `8f9e2b6`, `5a000c9`, `20d2d68`) — 宿主竞态、代理拦截、空目录崩溃与测试弹窗残留（✅ 已解决）**
  - **方案**：修复托盘启动管道竞态、原生回环请求绕过系统代理、空目录扫描保护；在 `tests/viewer.py` 和 `tests/desktop.py` 补全 `finally:` 自动关闭测试拉起的预览与访达窗口；修复加速后拖拽测试与后台扫描版本变更的竞争。

---

## 四、防反复踩坑检查清单（新会话必查）

1. **改版先查权限再测速**：只要重新安装或覆盖了 `/Applications/Kokomi-AI-Image-Finder.app`，测速或验收前必先确认「完全磁盘访问权限」已重开且 `运行日志.log` 无 `无权限`，绝不拿跳过外置盘的数据当真实性能。
2. **模拟测试要按真实 QQ 脏结构写**：测 QCE 解析不能只塞理想小数据，必须带真实 `null` 字段、空洞、`msgSeq` 并发和 10 万+ 体积量级做边界校验；验收来源数据必分拆核对 `d` / `f` / `q` 比例。
3. **只在一个地方修且进代码、进文档**：绝不用会话临时外部脚本绕过去就算完成；所有问题、当前状态和解决提交必须及时写回本文件与交接文档。
4. **守住红线**：严禁向上游推送、严禁公开隐私、严禁动用桌面真实数据跑测试、严禁下载 QCE 媒体文件（`$HOME/.qq-chat-exporter/resources` 始终 `0 B`）。
