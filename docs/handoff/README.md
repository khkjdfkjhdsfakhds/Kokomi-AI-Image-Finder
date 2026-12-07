# 扣扣米原图检索器（macOS 版）开发交接与问题台账

> 本文件是仓库内唯一需要维护的公开交接入口（禁止写入任何个人 QQ 号、群号、群名或本机用户名）。
> 上一轮长会话的完成结论**不可直接当作事实**；每次开工前须以本文件、`.codex-local/PROJECT_CONTEXT.md` 为索引，并用命令亲自核对源码、Git 状态、安装版与真实接口。

---

## 1. 当前仓库与版本状态（2026-12-07 实机终验更新）

- **活跃分支**：`feat/macos-stabilization-v2` @ `4dd899b`（基于 `feat/macos-port` `dbf0531` 与上游 `v1.42` / `ea5619c`，尚未推送 `origin` 或 `upstream`）。
- **已完成阶段**：第 1 阶段与第 2 阶段全部 10 项工程改造已合入，经独立 Code Review、Codex 只读全量 Diff 盲审修复，并通过本机隔离全量测试（16 套验证 + `--release` + `--keyboard` + 10k 基准 + 3 次连续 `tests/library.py`）、签名安装版部署与 7 项真机硬验收（全部零新增 `[ERROR]`）。
- **默认分支 `main`**：仍停留在 `b898d7e`（未合并 `feat/macos-port` 与 `feat/macos-stabilization-v2`）。
- **发版与打包状态**：本地正式签名包通过 `./scripts/build-macos.sh`（`KOKOMI_BUILD_HOST_TESTING=0`）产出并通过 `codesign --verify --deep --strict` 与 `--release` 验证；对应 `src/UpdateCheck.cs` 更新正文的 `-macos-arm64-v*.zip` / `.dmg` 正式发版流程与 SHA-256 校验留待统一发版节点补全。
- **工程卫生（符合 `AGENTS.md` 第 6 条）**：
  - 此前漂移的 8 个上游文件（`.gitignore`、`src/Models.cs`、`src/Query.cs`、`src/SourceArchive.cs`、`src/TomatoScramble.cs`、`src/DropInspect.cs`、`src/Program.cs`、`src/UpdateCheck.cs`）与 `assets/tokenizer/licenses/CLIP-MIT.txt` 行尾全部对齐上游，新增修改严格保留原文件 LF/CRLF，`git -c core.whitespace=cr-at-eol diff --check upstream/main..HEAD` 通过。
  - 所有 43 个 `src/*.cs` 经 Roslyn `-langversion:5` net48 编译校验无报错（Windows 实机 `csc.exe` 实编留待 Windows 环境核验）。

---

## 2. 缺陷台账与修复落地状态（2026-12-07 已全部闭合）

以下此前核实的 P0 / P1 / P2 缺陷已在 `feat/macos-stabilization-v2` 全部修清并经自动化 + 真机双渠道验证：

- **P0（全部已修复）**：
  1. **公开仓库隐私残留**：已清零（`0` 泄露），且提交 Diff 与提交信息扫描保持 `0` 隐私命中。
  2. **`ai_only` 方案 A 轻量全库重构**（`866d3c9`, `cdb903f`）：改为权威 SQLite v2 索引 + 按需加载分页，完整恢复小番茄混淆图、GIF/WebP 动图（含计数同步）、压缩图找原图与 `SimGlobal` 一致性（实机 57,888 去重库冷快照载入 `163 ms`、首屏 100 条 `19 ms`）。
  3. **后台对账瞬时消失防崩溃**（`bb2e183`）：安全区分真消失与权限拒绝，并发循环不再因瞬删文件抛出未捕获异常。
  4. **QCE 超大 JSON 与目录包真流式解析**（`8586544`）：macOS 引入 `Utf8JsonReader` 真流式解析（支持 `>25 MB` 任意缩进 JSON 与 `export-streaming-jsonl` 目录包），移除破坏性纯文本正则回退并对截断/零命中严格向上报错。
  5. **回复/转发消息归属精确性**（`8586544`）：引入结构化事件抽取模型，不再由引用/转发者顶替原发图人；同时解决同消息直发兼回复同图场景。

- **P1（全部已修复）**：
  6. **QCE 双号隔离、状态机与档位二桥接直拉/重洗**（`4ca6c50`, `702cecd`, `ab0da8f`, `b5f08a4`）：配置与状态表 v2 按 `self_uin` 分桶隔离与安全迁移；实现本地桥接 `msgSeq`/`msgId` 游标直拉与自动 HTTP 降级、事务级历史重洗（真机实测双号 3.3–3.5 s 上线，第 1 遍 102.6 s 处理 17,674 条，第 2 遍 19.8 s `changed_rows == 0` 严格幂等）、安静群 `skipped` 不弹窗、弹窗补拉自动先保存、`node` 清理与流式启动提示；`$HOME/.qq-chat-exporter/resources` 严守 `0 B`，`resources.jsonl` 从 `306.5 MB` 安全压缩至 `5.0 MB`。
  7. **实时监听零风暴与并发增量刷屏**（`d2d13d4`, `4dd899b`）：建立 `qq_map.json` / `image_sources.tsv` 索引查询，非图片删改不再误触发全盘重扫，修复撤销移动 FSEvents 时序竞争；实机新图落盘 **`1.13 s`** 自动上屏且无重读日志风暴。
  8. **后台对账加速与废弃 JSONL 防复活**（`bb2e183`, `d2d13d4`）：覆盖索引 + 分阶段计量 + `.migrated` 标记，真机 18.5 万记录稳态对账从 `94.6 s` 降至 **`35 ms`**。
  9. **时间线跨月与首发同源**（`f1cca58`）：修复跨月落盘日期倒跳，`display_time` 与“首发”严格同源绑定并标注 `time_source`。
  10. **桌面 UI 与原生桥**（`3834d30`）：单库筛选跨刷新保留、`#sideImg` 接入原生 `kokomiGridDrag` 拖拽桥、筛选退回恢复页码/滚动/选中位置、清理 Windows 残留文案。

- **P2（全部已修复）**：
  11–15. 已纳入 `nt_data/File` 与 `dataline` 及原生多 QQ 动态合并/自定义 `qq_multi` 子集（`b229883`）；恢复轻量化隐写与混淆门槛；`JsonCompatibility` 全入口剥离 UTF-8 BOM；`qq_map.json` 批量持久化与 `SightingKey` 对齐；支持 12 位 QQ 号与全员发送者搜索；修复 `drag-cache` 优雅清理与动图增量同步。

### 原待跟踪参考锚点（历史基线，问题已关闭）：

- 此前核实的详细 P0/P1/P2 文件行号如下，供回溯对照：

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

## 3. 测试覆盖情况、已知边界与运维注意事项（2026-12-07 更新）

`./scripts/verify-macos.sh` 现覆盖 **16 套验证**、**72 个鉴权+成功 HTTP 路由**，与真实桌面 / 浏览器用例全部零跳过（`0` skipped）通过：

1. **已闭合的原盲区**：
   - `tests/app.py --release`（真实 Quartz `NSWindow` + 自驱动 WKWebView 非钩子正式包验证）与 `--keyboard`（原生响应链 `⌘A`/`⌘Z`/`⌘W`/`⌘Q`）已纳入必跑验证；
   - `RecordVerificationRoute` 仅在鉴权通过且返回 `2xx`/`3xx` 后记录覆盖；
   - `tests/library-browser.mjs` 已强制覆盖全筛选框跨重载保留、FSEvents 新图自动上屏、`#sideImg` 原生拖拽与筛选退回位置；新增 10k 合成对账基准测试（稳态 40–47 ms）。
2. **明确未覆盖 / 需外部环境的边界**：
   - **Windows 实机编译与运行**：macOS 侧已通过 Roslyn `-langversion:5` net48 编译校验全部 43 个 `src/*.cs`，但实际 `csc.exe` 与 Windows 桌面端运行需在 Windows 环境执行。
   - **真实 WindowServer Finder 拖拽与 macOS TCC 授权弹窗**：自动化套无法替代手工拖出至 Finder 或真实触发 TCC 系统设置授权流程。
   - **重签名覆盖安装后需重新开关一次“完全磁盘访问权限”**：本机替换 ad-hoc 自签名的 `/Applications/Kokomi-AI-Image-Finder.app` 会变更 CDHash，导致系统隐私授权对 QQ 容器 `nt_data/Pic` 失效（软件已防呆保护现有 SQLite 缓存不被删光）；用户需在系统设置中关闭再开启一次权限即可恢复目录监听。
   - **上游 NapCat v4.18.42 启动监听器竞态**：NapCat 原始入口先执行初始化与 `await getLoginList()` 后再注册 `addKernelLoginListener`，当 QQ 底层连网速度快于读取历史列表时（本机 12-06/12-07 多次复现），会漏接 `onLoginConnected` 并长期停在 `WebUi User Panel Url`。本机运行包已留存 `.bak-pre-racefix` 备份并调整监听注册顺序恢复秒级上线；若升级外部 QCE 包遇到相同卡顿需关注上游是否修复。
   - **公开推送前 Git 提交身份卫生**：向公网推送前请确认全局/本地 `git config user.name` 与 `user.email` 已设置为公开昵称/邮箱，避免回退使用本机系统用户名作为提交作者头。

---

## 4. 已拍板执行完成的核心方案与上游回流拆分建议（2026-12-07）

本轮改造均保持与上游 Windows `v1.42`（`#if !MACOS` / `!isMac`）边界清晰解耦，后续如需合回原作者仓库，建议按以下 6 个独立主题拆分提交/PR（详见分支 `feat/macos-stabilization-v2`）：

1. **跨平台工程卫生与崩溃防护**：EOL 还原（`a0f1d6e`）、`JsonCompatibility` BOM 兼容（`61a83e5`）、`ReconcileRootsMac` 瞬删保护（`8dc038b`）、路由覆盖真实化（`c7ab0c2`）与 C# 5.0 语法对齐（`3d70cda`, `315a44c`）。
2. **`ai_only` 方案 A 权威图库与多 QQ 支持**：SQLite v2 归一化存储与覆盖索引（`866d3c9`）、`nt_data/File`/`dataline` 扫描、动态 `qq_all` 与自选 `qq_multi` 子集（`b229883`）。
3. **后台对账提速与零磁盘风暴监听**：`qq_map` / `image_sources` 索引查询、FSEvents 扩展名白名单路由与撤销移动竞态修复（`d2d13d4`, `cdb903f`, `4dd899b`）。
4. **桌面 UI 交互修复与原生桥接**：单库筛选持久化、`#sideImg` 原生 `kokomiGridDrag`、筛选退回位置保持与文案本地化（`3834d30`）。
5. **QCE 档位二引擎与双号隔离**：流式 JSON/JSONL 解析与准确回复归属、12 位号支持（`8586544`）、双号 `self_uin` 状态隔离与存储防线（`4ca6c50`）、桥接游标直拉与事务性重洗（`702cecd`）。
6. **时间线校准与发布级验证加固**：跨月截断与首发同源（`f1cca58`）、`--release` / `--keyboard` / 10k 基准实测补盲及终审稳健性加固（`ab0da8f`, `b5f08a4`）。

### 原已拍板决策摘要（留档备查）：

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
