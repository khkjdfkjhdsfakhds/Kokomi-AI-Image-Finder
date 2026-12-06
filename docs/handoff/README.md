# 扣扣米原图检索器（macOS 版）开发交接与问题台账

> 本文件是仓库内唯一需要维护的公开交接入口（禁止写入任何个人 QQ 号、群号、群名或本机用户名）。
> 上一轮长会话的完成结论**不可直接当作事实**；每次开工前须以本文件、`.codex-local/PROJECT_CONTEXT.md` 为索引，并用命令亲自核对源码、Git 状态、安装版与真实接口。

---

## 1. 当前仓库与版本状态（2026-12-06 独立核查）

- **活跃分支**：`feat/macos-port` @ `dbf0531`（已与 `origin/feat/macos-port` 同步；基线为上游 `v1.42` / `ea5619c`）。
- **默认分支 `main`**：仍停留在 `b898d7e`（仅包含初始文档脚手架），第 1 到第 3 期的全部功能与修复均未合入 `main`。
- **发版与打包状态**：尚无 macOS 正式发版脚本或 Release 标签；当前仅有本地临时签名的 `./scripts/build-macos.sh`（输出 `dist/Kokomi-AI-Image-Finder.app`），缺少对应 `src/UpdateCheck.cs:26-28` 更新检查正则的 `-macos-arm64-v*.zip` / `.dmg` 打包与 SHA-256 校验产物。
- **工程卫生欠账（违反 `AGENTS.md` 第 6 条）**：
  - 相对 `upstream/main`，8 个上游文件换行符发生漂移：`.gitignore`、`src/Models.cs`、`src/Query.cs`、`src/SourceArchive.cs`、`src/TomatoScramble.cs`（CRLF 变为 LF），以及 `src/DropInspect.cs`、`src/Program.cs`、`src/UpdateCheck.cs`（LF 变为 CRLF）。
  - `assets/tokenizer/licenses/CLIP-MIT.txt:22` 末尾多出一个空行。

---

## 2. 已独立核实的待修复问题清单

按严重程度与修复紧迫性分为 **P0 / P1 / P2**，所有结论均经源码逐行核对：

### P0 — 隐私泄露、运行崩溃、核心功能失效与数据损坏

1. **公开 GitHub 仓库 Issue 隐私泄露 — 已处理（2026-12-06）**
   - **已解决**：`#16`、`#19`、`#21`、`#22` 曾包含个人 QQ 号、群号、群名与容器目录标识；已于 2026-12-06 通过永久删除（含正文、历史编辑记录与全部评论）彻底清除，并对公开仓库剩余 18 条 Issue 与 21 条评论复扫确认 `0` 敏感信息残留。
   - **后续红线**：严禁再向公开仓库写入任何真实账号、群信息、本机用户名或路径。

2. **`ai_only`（仅显示 AI 图）破坏三大核心功能，且资源节省自相矛盾**
   - **小番茄混淆图 100% 丢失**：混淆图在像素与文本块被乱序后扫描必判为 `source == "none"`（`src/TomatoLibrary.cs:82`、`src/Query.cs:486, 506`）。macOS 版在 SQLite 加载、重建和实时监听路径提前剔除 `source == "none"`（`platform/macos/SqliteCache.cs:459-461, 507-509`、`src/Scanner.cs:853-854`、`src/ImageWatcher.cs:701-713`），导致图库里的小番茄混淆图完全无法被识别、显示和还原（仅拖入单图弹窗可用）。
   - **GIF / WebP 动图 100% 消失**：`ClassifyMetadata` 不解析 GIF，无 AI 元数据的 WebP 动图也为 `source == "none"`（`src/MetadataReader.cs:38-50, 73`），而 `RunAnimIndex` 只遍历已加载列表（`src/AnimIndex.cs:87-105`），导致筛选栏的动图计数永远为 `0`。
   - **压缩图找原图半残且与减负目标矛盾**：当前库相似图检索只扫已加载记录（`src/SimIndex.cs:518`），群里转手丢了元数据的压缩图既无法从网格发起“找相似图”，也搜不到非 AI 原图或其它压缩副本；与此同时，`SimGlobal`（`platform/macos/SqliteCache.cs:1087`）却**完全无视 `ai_only`**，仍把全部十几万张非 AI 图全量算出感知哈希并写入 `image_hashes.tsv`，且在 `all` 范围命中本库非 AI 图时错用“外部图库”分支生成条目（`src/SimGlobal.cs:135-165`），丢失群归属与发送者信息。
   - **去重前置过滤引发额外开销与漏合并**：Windows 原版先合并原图与缩略图、最后再筛选；macOS 在合并前按 `source != 'none'` 过滤，造成缩略图缓存到的 `sender_qq` 无法补给原图（`src/Dedupe.cs:140, 146`）、跨号 `extra_accounts` 退化为逐图 N+1 SQLite 查询（`platform/macos/SqliteCache.cs:972-1015`），且删除任意一张无关表情包都会因 `deletedCount > 0` 触发整库重建（`src/Scanner.cs:1157`）。

3. **后台对账遇到文件瞬时消失会直接崩溃中止**
   - 文件若在“目录枚举完成”到“解析元数据”之间被 QQ 清理或移走，`ClassifyMetadata` 会标记 `ReadFailed = true`，随后 `ReconcileRootsMac` 仍重新构造 `new FileInfo(df.FullPath)` 并读取 `fi.Length`（`src/Scanner.cs:749, 776, 1104-1119`），在并发循环内抛出未捕获的 `FileNotFoundException`，导致整轮后台对账直接失败。

4. **QCE 超过 25 MB 的导出文件解析失效并污染来源归属**
   - `RunSingleQceExport` 向 QCE 请求 `prettyFormat: true` 多行缩进 JSON（`src/QceControl.cs:1500`）。
   - `ParseQqJsonExport` 对 25 MB 以内文件整份加载，超过 25 MB 则切到按行解析 `ParseQqJsonByLines`（`src/QqExportParser.cs:26, 40, 56-91`），要求每条消息和 `chatInfo` 独占一行，遇到多行缩进 JSON 必然 `0` 命中，随后静默退回纯文本正则抓取 `ParseMacQceText`（`platform/macos/QceTextExport.cs:21-77`）。
   - **后果**：消息时间清零（`time = 0`）、回复/转发层级被破坏、图片被错误归给前文恰好出现的任意 QQ 号，甚至当文件名不匹配群号正则时误归为 `group = 0`（私聊）。

5. **回复 / 转发消息错误抢占原发图人归属**
   - `SourceImportMessage` 将消息顶层 `msg.resources` 一律记为直接发送 `kind = 'd'`（`src/SourceArchive.cs:494-500`）。当群友引用或转发他人图片时，QCE 会把引用图也放进 `msg.resources`，而主来源排序为 `'d' < 'f' < 'q'`（`src/SourceArchive.cs:605`），导致**引用/转发者顶替了原发图人**。

---

### P1 — QCE 双号与导出架构缺陷、磁盘重读风暴、时间线错位与高危 UI 缺陷

6. **QCE 双号配置互斥与分片补拉机制缺陷**
   - **双号共用全局清单与无账号隔离的状态表**：`qce_export_groups` / `qce_export_friends` 为全局单列表（`src/Models.cs:58-61`），`qce_export_state.json` 中 `groups` 仅以群号为键（`src/QceControl.cs:822`），没有区分登录账号。切换账号同步必然导致另一账号独有群报错并弹窗（`src/QceControl.cs:976-990`）；在号 A 下打开设置点保存会静默抹掉号 B 尚未导出过的群（`src/QceControl.cs:654-693`）；双方共同加入但入群时间不同的群会互相覆盖 `history_complete` 状态。
   - **虚假标“已导完”锁死历史回溯**：`qce_new_group_days`（默认 30 天，`src/Models.cs:62`）窗口导出结束后，多个分支会无条件写死 `history_complete = true`（`src/QceControl.cs:1236, 1276, 1312-1328`），即使用户之后把天数改成 `365` 或 `0`（全部历史），补拉按钮也因检查 `!history_complete` 而拒绝补拉（`src/QceControl.cs:582, 834-846`）。
   - **软件本体未实现按消息序号（`seq`）续拉，分片策略存在退化与丢段风险**：
     - `RunSingleQceExport` 仍只传起止时间戳（`src/QceControl.cs:1489-1511`），遇大群仍是慢速时间锚点回扫；上轮手工绕过瓶颈靠的是会话内一次性直连脚本，未合入软件本体。
     - 遇 `2004007` 限流时 `maxSpan = Math.Min(maxSpan, subSpan)` 会把该群后续全部历史永久锁死成 `1` 天一片（`src/QceControl.cs:1408`）。
     - `qce_new_group_days == 0` 且新版 QCE 返回“成功但 0 条消息”时，未判空终止，可能一路回推到 2000 年产生三百多个空任务（`src/QceControl.cs:1351-1376`）。
     - 若某群存在超过 30 天的无消息空窗期，退避到 `2004000` 后在补洞模式会执行 `ClearPendingGapAndPromoteTail`（`src/QceControl.cs:1249-1250, 1423`），静默跳过更早区间的断层。
   - **半自动启停越权且无头运行易卡死**：顶栏半自动按钮与补拉按钮把 `semiAuto` 设为 `true`，绕过 `qce_auto_control = false` 的开关限制强行启停 QCE 和关闭桌面 QQ（`src/QceControl.cs:813-814, 852, 890, 1014`），与界面开关说明及旧版文档矛盾；无头启动 `launcher-user.sh` 丢弃全部终端输出并关闭输入，需要扫码或报错时表面只能干等 180 秒超时（`platform/macos/QceProcesses.cs:242-278`、`src/QceControl.cs:903-912`）；`StopQce` 进程识别漏掉了由 `node` 直接托管的 QCE 服务进程（`platform/macos/QceProcesses.cs:129-142`）；软件也从不清理或轮转 `~/.qq-chat-exporter/resources.jsonl` 等只增不减的日志。

7. **实时监听每次收图重读约 165 MB 硬盘，且删临时文件误触发全盘扫描**
   - **缓存死代码与双重全盘流式重扫**：`LoadQqMap(string folder)` 在整个仓库零调用（`src/QqMap.cs:168, 241-243`），导致 `_qqMapCached` 永远为 `null`。每收到一张新图（哪怕开启了 `ai_only` 且新图并非 AI 图），`ImageWatcher` 都会先从头到尾流式读一遍完整 `qq_map.json`（约 60–62 MB，并为全文件每个键分配字符串），再线性扫一遍完整 `image_sources.tsv`（约 99–103 MB），随后按延时再全量重读 `image_anim.tsv` 与 `image_hashes.tsv` 并连续触发两次全堆阻塞垃圾回收（`src/ImageWatcher.cs:592, 618, 775-776`、`src/SimIndex.cs:437`、`src/SimGlobal.cs:276`）。
   - **误触发全盘重枚举与持锁磁盘 IO**：FSEvents 收到任意非图片文件删除（如 `.tmp`、`.DS_Store`）都会被 `ReconcileDirectoryEvent` 标为目录溢出（`src/ImageWatcher.cs:247`），触发 18.5 万文件全量重扫；批量删图时还在 `_stateLock` 锁内逐个执行 `File.Exists`（`src/ImageWatcher.cs:660-662`），阻塞前端查询接口。

8. **后台对账耗时过长（约 94.5 秒 / 18.5 万文件）及废弃缓存复活隐患**
   - `cache_entries` 使用 `WITHOUT ROWID` 并内联最大 20 KB 的 `prompt` 文本，同时 SQLite 页缓存仅 4 MB（`cache_size = -4000`）且关闭内存映射（`mmap_size = 0`），缺少仅含路径/修改时间/大小/来源的覆盖索引（`platform/macos/SqliteCache.cs:182-204`）。
   - 配合 4 目录并发批屏障、每目录多次 `lstat`/`access`/`realpath` 以及先按目录比对、再全根目录扫一遍删除路径、若 `deletedCount > 0` 再扫第三遍并重载映射表的三遍扫描（`src/Scanner.cs:986-1175`、`platform/macos/SqliteCache.cs:656-812`），导致后台对账长期接近百秒。
   - 已废弃的 `tiefsee_filter_cache.jsonl` 仍留在磁盘；若用户日后为重扫删掉 `.sqlite`，首次启动会重新把旧 JSONL 里的陈旧记录迁移回来（`platform/macos/SqliteCache.cs:259-354`）。

9. **时间线（`display_time`）错位与日期跳跃**
   - **跨月缓存倒跳 30 天**：`TryResolveQqMonthDisplayTicks` 只替换年和月、保留文件修改时间的“日”和时分秒（`src/Query.cs:144-157`）。例如 11 月 30 日发送、12 月 1 日才落盘到 `2026-11/` 的图片，会被算成 `2026-11-01`，倒跳整整一个月；集中迁移或补下载同日图也会堆叠在同一天且界面无“估算日期”提示。
   - **时间与首发来源自相矛盾**：`chat_time` 取所有出现记录的最早时间（`src/SourceArchive.cs:581-593`），而主来源 `TryGetPrimarySourceLocked` 先按 `'d' < 'f' < 'q'` 排序（`src/SourceArchive.cs:605`），常导致信息栏写着 `时间：2024-05`，下方 `首发：` 却写 `2026-11`；群友转发旧图也会因全局最早时间把当前月份视图里的图拉回多年前。

10. **界面交互与 Mac 原生桥梁缺陷**
    - **重开/刷新覆盖单库筛选**：`init()` 先恢复 macOS 单库保存的筛选状态（`web/index.html:1471, 2465-2473`），紧接着第 `1474-1486` 行又无条件用全局旧键 `tf_origin`/`tf_sort`/`tf_date` 等将其覆盖并在首次查询写回本地存储，导致跨库筛选状态串台。
    - **右侧预览图无法在独立窗口拖出原图**：主网格已接入 `kokomiGridDrag` 原生拖拽桥（`web/index.html:2927-2931`、`platform/macos/GridFileDrag.swift:60-66`），但 `#sideImg` 仍只写 WebKit 不支持的 Chromium `DownloadURL`（`web/index.html:809, 2943-2948`），导致右侧提示“可直接拖到文件夹”的承诺失效。
    - **安静群增量同步误报失败弹窗**：没有新消息的群后端返回 `status: "skipped"`（`src/QceControl.cs:1334-1340`），前端只把 `completed`/`success` 视为成功（`web/index.html:3960-3962`），导致每次增量同步都会误弹 `部分群没有导出成功`。
    - **弹窗点补拉丢修改**：`#btnModalBackfill` 直接关闭 `#qceModal` 并开跑补拉（`web/index.html:869`），未先保存弹窗里刚勾选的群、天数或私聊开关。

---

### P2 — 漏扫目录、隐写扫描阈值、BOM 兼容与其余工程细节

11. **NTQQ `nt_data/File` 与 `dataline` 漏扫**：`platform/macos/QqData.cs:14-23` 只写死扫描 `nt_data/Pic`，聊天里通过“文件”发送的无损原图完全未被收录；且这类文件保留原文件名，不具备 `32` 位 MD5 命名格式，即使 QCE 导出也无法通过 `r.md5` 命中 `SourceArchive`（`src/SourceArchive.cs:646`）。
12. **`fast_alpha_only: true` 漏识别 RGB 隐写且 macOS 去掉了小图门槛**：开启 `fast_alpha_only` 时跳过全部 `colorType == 2` RGB PNG 与透明图中的 RGB 通道隐写（`src/MetadataReader.cs:120`、`src/StealthPng.cs:35, 54-55`）；同时 `#if MACOS` 删掉了上游 100 KB / 512 px 门槛（`src/MetadataReader.cs:112-119`，界面提示却未改），连 8×8 小表情包也打开文件流做 PNG 隐写预检；切换该选项会把版本要求从 `11` 提至 `12`，令整库所有非 AI 文件（含 JPEG/GIF/WebP）全部失效重扫（`src/Program.cs:279-283`、`platform/macos/SqliteCache.cs:684`）。
13. **JSON BOM 兼容缺口**：`platform/macos/JsonCompatibility.cs:15-26` 字符串反序列化不会剥离 `\uFEFF`，仅部分调用方手动 `TrimStart`，HTTP 响应字符串等入口仍不满足 `AGENTS.md` 第 6 条。
14. **跨切片性能与同步债务**：
    - `MergeAndSaveQqMap` 每次写分片全量读取/序列化/重写 60 MB `qq_map.json`（`src/QqMap.cs:32-77`），且 macOS 流式读卡掉数字类型 QQ 值（`src/QqMap.cs:281-297`）。
    - `QceSync.cs:236, 245` 每导入一片重扫 103 MB `image_sources.tsv` 建去重键后立刻丢弃；`SightingKey` 缺群号且区分大小写（`src/SourceArchive.cs:216-222`）；若 `qce_export_dir` 经过符号链接会导致每次同步重复解析两遍（`src/QceSync.cs:215, 338`）。
15. **其他边界缺陷与体验细节**：
    - `PureQqRe`（`src/Program.cs:65`）只匹配到 11 位数字，会静默丢弃 12 位群号/QQ 号（其余多处正则已支持 12 位）。
    - 发送者筛选 `qq` 仅匹配主发图人 `r.sender_qq`（`src/Query.cs:293`），而不像群筛选检索所有出现记录（`src/Query.cs:262`）。
    - 删除 `全部 QQ 账号` 不会清理已缓存单账号根的温缓存，且删除与扫描对根路径的互斥判断不统一（`src/LibraryDelete.cs:278-284, 307, 313`）。
    - `AnimIndex` 未在后台对账期间暂停（`src/AnimIndex.cs:89`），且快照启动后直到 94 秒对账结束才触发扫描（`src/Scanner.cs:1194`）；前端 `resumeOrScan`/`pollScanStatus` 也漏掉同步动图计数。
    - `drag-cache` 拖出后的临时原图在整个运行期不清理，仅下次启动时清空（`platform/macos/GridFileDrag.swift:26, 166`）。
    - `TomatoLibrary.cs:83-85` 在 macOS 下移除了 30 KB 最小体积门槛，小表情图也会送去 `SKCodec` 解码试错并塞满 `tomato_checked.tsv`；小番茄切换原图/缩略图副本后右栏 `it._dims` 分辨率不刷新。
    - `web/index.html` 仍保留多处 Windows 残留文案（`#helpModal:944` 链接指向 Windows 原版仓库、`1049` 行“开始菜单”、`634` 行隐写门槛说明、`760` 行 QCE 两个版本提示）。

---

## 3. 测试覆盖情况与已知盲区

`./scripts/verify-macos.sh` 目前覆盖了 14 组合成 HTTP 契约、SQLite/BOM 迁移、APFS/FAT32 硬链接降级、`NSPasteboard` 读取、无头 Chrome（若存在）与部分签名 `HostTest` WebKit 流程，但存在以下已核实的盲区：

1. **未测正式包（非测试钩子版）与原生快捷键链**：`verify-macos.sh` 只编测 `KOKOMI_BUILD_HOST_TESTING=1` 版本，从不运行 `tests/app.py ... --release`（生产包构建）和 `--keyboard`（`⌘A`/`⌘Z`/`⌘W`/`⌘Q`）。
2. **路由覆盖统计失真**：`src/HttpServer.cs:67` 在鉴权与参数校验之前即调用 `RecordVerificationRoute`，403/400/500 响应也算“已覆盖”。
3. **拖拽测试未覆盖真实鼠标时序与 `#sideImg`**：`tests/app-desktop.py:152-177` 构造合成 `NSEvent` 并在失败时走私有剪贴板回退（`platform/macos/GridFileDrag.swift:91, 136-144`），未测试真实 WindowServer 拖拽到 Finder 的交付与 `#sideImg` 拖出。
4. **浏览器重载测试漏检筛选框**：`tests/library-browser.mjs:116-120` 只断言搜索框和右侧标题，未断言 `originFilter`/`sortSelect`/`dateFilter`/`starOnly`，放过了上述第 10 项的筛选覆盖 bug。
5. **权限与文件选择器仅测取消/桩路径**：`tests/contracts.py:60-66` 仅测取消弹窗，`tests/qq.py` 用 `chmod 000` 模拟隐私拒绝并启用 `KOKOMI_VERIFY_QQ_SETTINGS=1` 桩路径，无法测真实 macOS 完全磁盘访问权限与重签名后权限失效。
6. **QCE 全靠假接口，样本全为几十张小图**：`tests/qce.py` 使用本地 Mock HTTP 与空循环 `QQ.app`；全部测试夹具不超过 40 张小 PNG，无法暴露 18 万文件扫描性能、>25 MB JSON 解析失效、限流退避死锁或 `skipped` 弹窗。

---

## 4. 已拍板的关键决策与补充需求（2026-12-06）

以下范围与产品取向已与用户确认拍板，后续按统一规格书（`.codex-local/specs/macos-stabilization-and-qce-v2.md`）分批推进：

1. **`ai_only`（仅显示 AI 图）方案 A**：关闭底层强制剔除，改为 SQLite 轻量索引 + 按需分页，在保持低内存与 1–1.5 秒冷启的同时，彻底恢复小番茄混淆图、GIF / WebP 动图与压缩图找原图，并将 `SimGlobal` 与当前库一致化。
2. **纳入 `nt_data/File` 与 `dataline` 扫描**：补全通过聊天“文件”及传输通道收发的图片（含非 32 位 MD5 命名文件的内容 MD5 计算与来源档案对齐）。
3. **QCE 档位二升级 + 历史重洗**：在软件内直连本地桥接按消息序号/游标高速直拉为主、支持 >25 MB 真流式解析导出为兜底，彻底隔离双号配置与状态、修复回复抢占首发与交互故障；完工后用高速通道重洗历史脏来源数据，并同步修复时间线跨月倒跳与矛盾日期。
4. **补充需求与暂缓项**：
   - **清空筛选保持浏览位置**：退出或清空 QQ / 模型 / 群 / 找相似图筛选时，恢复进入前所处的页码、滚动位置与选中图。
   - **原生多 QQ 动态合并 + 自选组合**：升级 `qq_all` 自动动态发现全部可用 QQ 号，并原生支持从多个 QQ 号里自由勾选指定子集组成独立合并图库。
   - **空格看图快捷键暂缓**：本次不加，留待后续需要时再补。
   - **不配置额外 Git/Agent Hooks 门禁**：暂不安装自动卡关脚本。
   - **上游回流洁净度要求**：还原 8 个上游文件换行符，保持 Windows 分支（`#if !MACOS` / `!isMac`）完整兼容，并按通用改进与 macOS 适配主题清晰拆提交，方便后续同步给原作者。
   - **硬性实测验收项**：收尾除 `--release`、`--keyboard`、真机 QCE 与 Codex 盲审外，必须端到端实测新图落盘后不点手动刷新即可自动更新显图。
