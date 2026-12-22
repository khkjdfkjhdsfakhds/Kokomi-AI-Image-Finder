# 扣扣米原图检索器（macOS 版）开发交接与问题台账

> 本文件是仓库内唯一需要维护的公开交接入口（禁止写入任何个人 QQ 号、群号、群名或本机用户名）。
> 独立 Bug 台账与坑点追踪见 [docs/BUGS.md](../BUGS.md)；上轮会话结论不可直接当作事实，每次开工前须以本文件、[docs/BUGS.md](../BUGS.md)、`.codex-local/PROJECT_CONTEXT.md` 为索引，并用命令亲自核对源码、Git 状态、安装版与真实接口。

---

## v2.0 T9

桌面界面接入临时回收站、同图参数、堆叠、同提示词、跨图库星标和目标清单。手机页沿用上游页面和虚拟图库切换协议。配对请求通过 HostActivation 唤起主窗口，Takoma 通过 AppleScript 切换浏览器并提示粘贴，登录启动通过 LaunchAgent 管理。[使用与 SQLite 回退步骤](../macos.md)

Windows 11 虚拟机使用系统 `csc.exe` 编译主程序和安装包，并在独立临时数据目录验证桌面页、手机页、健康接口和正常退出。两份 HTML 来自 EXE 内嵌资源。测试结束后清理临时目录并挂起虚拟机。

201,600 张合成图片基准覆盖两个 QQ 账号和 24 个目录，使用实编 v1.44 创建旧库。升级首次可查用时 534 ms，重读 10,080 张有元数据的图和 0 张普通图。热重启首次可查用时 400 ms，后台对账用时 527 ms，打开 0 张图、全量重建 0 次。单图监听用时 1,125 ms，全量重建 0 次。占位规则开关和编辑的前台耗时分别为 89.90 ms、73.25 ms，均无重建和读图，后台重算也打开 0 张图。60 次分页查询 p95 为 26.87 ms，分页数据库锁累计等待 0.001953 ms，运行日志有 0 条 `[ERROR]`。

本地生产包位于 `dist/Kokomi-AI-Image-Finder.app`。实体 Android 客户端的 Wi-Fi 配对、Finder 中的手工拖放、真实登录和自动化授权弹窗需要在对应设备和会话中验证。个人图库实测需等用户批准替换已安装的应用。


## 1. 当前仓库与版本状态（2026-12-07 双号全量终验收口）

- **活跃分支**：`feat/macos-stabilization-v2`（基于 `feat/macos-port` `dbf0531` 与上游 `v1.42` / `ea5619c`，仅本地提交，尚未推送 `origin` 或 `upstream`）。核心阶段提交已完整落地：`4dd899b`、`b2a8f6f`、`20d2d68`、`8fbe71b`、`40c1643`、`54e96d1` 及本次文档收口提交。
- **已完成阶段**：第 1 阶段与第 2 阶段全部 10 项工程改造、第 3 阶段性能攻关（PNG 顺序读取、单遍对账、`dir_snapshot` 与 QCE 桥接 `null` 判空 / 500 分页 Keep-Alive / 批量重索引延后 / 窗口截断重洗），均已合入并完成独立 Code Review、Codex 只读全量 Diff 盲审、隔离全量自动化验证、外置库原生 APFS 迁移与双号真实全量重洗闭环。
- **默认分支 `main`**：仍停留在 `b898d7e`（未合并 `feat/macos-port` 与 `feat/macos-stabilization-v2`）。
- **发版与打包状态**：本地正式签名包通过 `./scripts/build-macos.sh`（`KOKOMI_BUILD_HOST_TESTING=0`）产出并部署至 `/Applications/Kokomi-AI-Image-Finder.app`，通过 `codesign --verify --deep --strict` 与 `--release` 验证；对应 `src/UpdateCheck.cs` 更新正文的 `-macos-arm64-v*.zip` / `.dmg` 正式发版流程与 SHA-256 校验留待统一发版节点补全。
- **工程卫生（符合 `AGENTS.md` 第 6 条）**：
  - 此前漂移的 8 个上游文件（`.gitignore`、`src/Models.cs`、`src/Query.cs`、`src/SourceArchive.cs`、`src/TomatoScramble.cs`、`src/DropInspect.cs`、`src/Program.cs`、`src/UpdateCheck.cs`）与 `assets/tokenizer/licenses/CLIP-MIT.txt` 行尾全部对齐上游，新增修改严格保留原文件 LF/CRLF，`git -c core.whitespace=cr-at-eol diff --check upstream/main..HEAD` 通过。
  - 所有 43 个 `src/*.cs` 经 Roslyn `-langversion:5` net48 编译校验无报错，且通过 `python3 scripts/check-web-js.py`。

---

## 2. 缺陷台账与修复落地状态（2026-12-07 已全部闭合）

以下此前核实的 P0 / P1 / P2 及第 3 阶段实机排查出的 `BUG-18`、`BUG-19`、`BUG-20` 与 `ENV-01`（APFS 存储迁移）已在 `feat/macos-stabilization-v2` 全部修清并完成自动化与双号真实全量验证（完整根因与复盘见 [docs/BUGS.md](../BUGS.md)）：

- **P0（全部已修复）**：
  1. **公开仓库隐私残留**：已清零（`0` 泄露），且提交信息与 Diff 扫描保持 `0` 隐私命中。
  2. **`ai_only` 方案 A 轻量全库重构**（`866d3c9`, `cdb903f`）：改为权威 SQLite v2 索引 + 按需加载分页，完整恢复小番茄混淆图（`31` 张）、GIF/WebP 动图（`3,617` 张含计数同步）、压缩图找原图与 `SimGlobal` 一致性（全量去重库 `64,736` 张，冷快照载入 `163 ms`–`2.35 s`、首屏 100 条 `19 ms`）。
  3. **后台对账瞬时消失防崩溃**（`bb2e183`）：安全区分真消失与权限拒绝，并发循环不再因瞬删文件抛出未捕获异常。
  4. **QCE 超大 JSON 与目录包真流式解析**（`8586544`）：macOS 引入 `Utf8JsonReader` 真流式解析（支持超过 25 MB 任意缩进 JSON 与 `export-streaming-jsonl` 目录包），移除破坏性纯文本正则回退并对截断/零命中严格向上报错。
  5. **回复/转发消息归属精确性**（`8586544`, `40c1643`）：引入结构化事件抽取模型；并于 `40c1643` 修复 `platform/macos/QceBridge.cs` 对 NTQQ 全字段 `null` 占位元素（`"picElement": null` 等）未判 `ValueKind == JsonValueKind.Object` 导致丢失回复/转发分支的问题（`BUG-18`）。

- **P1 与第 3 阶段性能/桥接专项（全部已修复）**：
  6. **QCE 双号隔离、档位二桥接直拉与窗口重洗**（`4ca6c50`, `702cecd`, `ab0da8f`, `b5f08a4`, `20d2d68`, `40c1643`, `54e96d1`）：
     - 配置与 `qce_export_state.json` v2 按 `self_uin` 彻底隔离；`BUG-19` 将桥接群分页由 `250` 提至 `500` 并改用静态 `BridgeHttpClient` HTTP/1.1 Keep-Alive 复用；`54e96d1` 在 `src/HttpServer.cs`、`src/QceControl.cs` 与 `web/index.html` 落地按 `recleanse_start` / `recleanse_days` / `use_new_group_days` 截断重洗与断点头尾保留；`20d2d68` + `40c1643` 将多群重洗时的 `qq_map.json` 重算与 SQLite 来源同步（`_macDeferSourceSqliteSync`）统一延后至整批结尾单次执行（`BUG-20`）。
     - 注：用户于 2026-12-07 下午拍板放弃好友私聊同步（`BUG-21`，双号保持 `include_friends: false`、`friends: []`）。
  7. **实时监听零风暴与并发增量刷屏**（`d2d13d4`, `4dd899b`）：SQLite 索引查归属、FSEvents 扩展名白名单与撤销恢复路径显式传入，实机新图落盘 **`1.13 s`** 自动上屏。
  8. **后台对账提速、PNG 顺序读与原生 APFS 迁盘**（`bb2e183`, `d2d13d4`, `20d2d68`, `8fbe71b`）：
     - `20d2d68` 修复 `src/MetadataReader.cs` 多 `IDAT` 块 4 KB 随机 `Seek` 抖动（128 块 PNG `Seek` 次数 `134 -> 0`，稀疏镜像冷读 `5,093.7 ms -> 116.8 ms` 提速 `43.6×`）。
     - `8fbe71b` 合并对账为单遍 BFS（`EnumerateTreeSinglePassMac`）并为不可变往月 QQ 叶目录建立 `dir_snapshot` 快照，在 192k 实机全库授完 TCC 全盘权限后将稳态重启对账从 `172.4 s` 压至 **`0.8 s`（`817 ms`）**。
     - `ENV-01` 完成从 `/Volumes/T7/QQ/QQData.sparsebundle` 到原生 APFS 宗卷 `QQData-APFS`（`disk7s2`，`/etc/fstab` UUID 静默挂载，`owners on`）迁移：改用 DiskImages2 只读挂载 + 4 路 Python `shutil.copy2` 分片达成 `345.5–400 MB/s`（`101.34 GB` 耗时 `318.6 s`、`9.9 s` 零差异全树核验）；原生 APFS 下 182,917 文件遍历仅 **`3.34 s`（`54,771 files/s`）**、200 张 PNG 连续读 **`0.36 s`（`686.1 MB/s`）**、Kokomi 启动对账 **`2.3 s`**（`skippedDirs=69`）。
  9. **时间线跨月与首发同源**（`f1cca58`）：修复跨月落盘日期倒跳，`display_time` 与“首发”严格同源绑定并标注 `time_source`。
  10. **桌面 UI 与原生桥**（`3834d30`）：单库筛选跨刷新保留、`#sideImg` 接入原生 `kokomiGridDrag` 拖拽桥、筛选退回恢复页码/滚动/选中位置、清理 Windows 残留文案。

- **P2（全部已修复）**：
  11–15. 纳入 `nt_data/File` 与 `dataline` 及原生多 QQ 动态合并/自选 `qq_multi` 子集（`b229883`）；恢复轻量化隐写与混淆门槛；`JsonCompatibility` 全入口剥离 UTF-8 BOM；`qq_map.json` 批量持久化与 `SightingKey` 对齐；支持 12 位 QQ 号与全员发送者搜索；修复 `drag-cache` 优雅清理与动图增量同步。

### 原待跟踪参考锚点（历史基线，问题已关闭）：

以下为问题定位期核实的原始锚点，供回溯对照：

### P0 — 隐私泄露、运行崩溃、核心功能失效与数据损坏

1. **公开 GitHub 仓库 Issue 隐私泄露 — 已处理（2026-12-06）**
   - **已解决**：`#16`、`#19`、`#21`、`#22` 曾包含个人 QQ 号、群号、群名与容器目录标识；已于 2026-12-06 通过永久删除徹底清除，并对公开仓库剩余 18 条 Issue 与 21 条评论复扫确认 `0` 敏感信息残留。
   - **后续红线**：严禁再向公开仓库写入任何真实账号、群信息、本机用户名或路径。

2. **`ai_only`（仅显示 AI 图）破坏三大核心功能，且资源节省自相矛盾（已由方案 A 解决）**
   - 小番茄混淆图（`src/TomatoLibrary.cs`、`src/Query.cs`）、GIF/WebP 动图（`src/AnimIndex.cs`）、压缩图找原图与 `SimGlobal` 一致性（`src/SimIndex.cs`、`src/SimGlobal.cs`、`platform/macos/SqliteCache.cs`）已于 `866d3c9` / `cdb903f` 全部重构恢复。

3. **后台对账遇到文件瞬时消失崩溃（已由 `bb2e183` 解决）**
   - 已在 `src/Scanner.cs` 区分文件真消失与权限拒绝，并发循环安全跳过。

4. **QCE 超过 25 MB 导出文件解析失效并污染来源归属（已由 `8586544` 解决）**
   - 已切为 `prettyFormat: false` 与 `Utf8JsonReader` 真流式解析，移除破坏性纯文本正则回退。

5. **回复 / 转发消息错误抢占原发图人归属（已由 `8586544`、`40c1643` 解决）**
   - 已以结构化事件区分 `'d'` / `'f'` / `'q'` 并修复 NTQQ `null` 字段误判。

---

## 3. 测试覆盖与实机双号验收结果（2026-12-07 更新）

### 3.1 自动化测试覆盖

- `./scripts/verify-macos.sh`：**16 套验证**（含 `tests/qce.py` **44 个单测与集成用例** + `browser` + `signed`、72 个鉴权且返回 `2xx`/`3xx` 的真实 HTTP 路由、Chrome UI 自动化、10k 合成对账基准），`0` 跳过、`0` 残留测试进程。
- `--release` 正式包（`KOKOMI_BUILD_HOST_TESTING=0`：`tests/app.py --release`）与 `--keyboard`（原生响应链 `⌘A`/`⌘Z`/`⌘W`/`⌘Q`）全通过。
- `python3 scripts/check-web-js.py` 通过；全部 43 个 `src/*.cs` 通过 Roslyn `-langversion:5` net48 编译检查；`tests/library.py` 连续 3 次复跑通过。

### 3.2 真机全量实测验收（192k 授权全库 + 原生 APFS + 双号 QCE 档位二全量重洗）

- **192k 真实全库与原生 APFS 实测**：
  - `GET /api/scan_status`：`total = 192,389`，`deduped = 127,667`，`stats.all = 64,736`（`novelai = 2,431`，`comfyui = 2,065`，`other_ai = 788`，`ai = 8,932`，`tomato = 31`，`anim_count = 3,617`），`unmatched_ai_count = 1,564`。
  - 原生 APFS 启动对账 **`2.3 s`**（`skippedDirs = 69`）；`Pic/`（`182,917` 文件）8 线程遍历 + `lstat` 仅 **`3.34 s`（`54,771 files/s`）**；200 张 PNG 连续读取（`245.87 MB`）仅 **`0.36 s`（`686.1 MB/s`）**。
- **双号全量重洗闭环（基于 `54e96d1` 安装版，按 `2026-08-01` 窗口截断）**：
  - **小号（Phase 3A）**：15 个在线群（`14` 个健康群 + `1` 个 NTQQ 永久归档群 `result=-2`），规范 11 列达 **`297,421`** 行（`d=276,255`、`f=14,654` [`4.9%`]、`q=6,512` [`2.2%`]、`f+q=21,166` [`7.1%`]），`0` 次桥接掉线，每 6 群批次严格仅触发 **`1`** 次 SQLite 重索引，8 月前旧记录 100% 保留并新恢复 `+452` 条 8 月前转发/引用记录，安静群二遍重洗 `changed_rows=0`，`0` 条 `[ERROR]`。
  - **主号（Phase 3B）**：60 个配置群（`55` 个健康群 + `5` 个永久归档/非群成员群 `result=-2` / `2004010`），18/18 批拉取 `1,617,543` 条消息总耗时 **`1,325.24 s`（`22.1 分钟`）**，写出规范 11 列 **`691,975`** 行（`d=566,128`、`f=30,217`、`q=95,630`、`f+q=125,847` [`18.2%`]）；仅 B14 遇 1 次偶发 `oidb.0x8bb` 超时降级并由 1 次 `3.16 s` 洁净重启重试零掉线通过；安静群复跑 `changed_rows=0`；`pre_aug` 零真实丢失（`3,258` 条 7 列升级为 `3,256` 条规范 `d/f/q` 与窗口尾行 + `2` 条去重）；新增 `+1,532` 行日志含 `0` 条 `[ERROR]`。
  - **双号联合归档与运行不变量**：联合规范 11 列 **`989,396`** 行（`f+q = 147,013`），主号群内 `legacy_post_aug = 0`，`unmatched_ai_count` 降至 **`1,564`**（自 `1,578` 下降）；`$HOME/.qq-chat-exporter/resources` 严守 **`0` 文件 / `0 B`**（`resources.jsonl = 8,940,654 B`），`qce_auto_control = false`，40653 端口已关闭，桌面 QQ 运行正常，`0` 个残留 QCE/Preview/Pixea 窗口。

### 3.3 明确未实测边界（Unverified Boundaries）

1. **Windows 实机 `csc.exe` 编译与桌面端运行**：v1.44 阶段仅运行本地 Roslyn C# 5 / net48 编译。v2.0 已补做 Windows 11 编译和运行验证，见上方 T9 记录。
2. **真实 WindowServer 手工拖拽至 Finder 与首次 TCC 授权弹窗**：本轮未人工实操真实 WindowServer 拖拽到 Finder 桌面与首次系统弹窗授权限（自动化测试已覆盖原生剪贴板写入与 `drag-cache` 载荷；本机已重授「完全磁盘访问权限」并确认日志 `0` 权限错误）。
3. **本地 Git `user.name` / `user.email` 身份卫生**：本机默认 Git 提交作者头使用本地系统用户名与主机名；未来向任何公共远端推送前，必须先配置公开昵称/邮箱并按需清洗/重写公开分支提交作者头。
4. **外部运行包与系统机制提示**：替换重签 `.app` 会因 CDHash 变更令 TCC 失效（须在系统设置重开关一次权限并核验日志无 `无权限`）；本机外置 `$HOME/Applications/NapCat-QCE-macOS-arm64-v6.4.3/napcat.mjs` 留有监听器竞态热修（`.bak-pre-racefix`），升级外部 QCE 运行包时需复查。

---

## 4. 已拍板执行完成的核心方案与上游回流拆分建议（2026-12-07）

本轮改造保持与上游 Windows `v1.42`（`#if !MACOS` / `!isMac`）边界清晰解耦。后续如需合回原作者仓库，建议按以下独立主题拆提交/PR（强烈建议把通用收益极高的 `20d2d68` PNG 顺序读作为独立双端 PR 率先提交）：

1. **【独立通用 PR 候选】PNG 多 `IDAT` 顺序流式读取与缓冲优化（`20d2d68` 核心 `src/MetadataReader.cs`）**：
   - 将 `ReadPngTextChunksFromStream` 4 KB 随机 `FileStream.Seek` 循环改为 256 KB 缓冲顺序跳过（超过 2 MB 才 `Seek`）并放大扫描流缓冲。128 块 PNG 寻道次数从 `134` 降至 `0`、稀疏镜像冷读提速 `43.6×`，Windows 与 macOS 均直接受益，不依赖任何 macOS 专用适配器，最适合独立发给上游。
2. **跨平台工程卫生、BOM 兼容与崩溃防护**：EOL 还原（`a0f1d6e`）、`JsonCompatibility` BOM 兼容（`61a83e5`）、`ReconcileRootsMac` 瞬删保护（`8dc038b`）、路由覆盖真实化（`c7ab0c2`）与 C# 5.0 语法对齐（`3d70cda`, `315a44c`）。
3. **`ai_only` 方案 A 权威图库、多 QQ 与对账提速**：SQLite v2 归一化存储与覆盖索引（`866d3c9`）、`nt_data/File`/`dataline` 扫描与动态 `qq_all`/`qq_multi` 子集（`b229883`）、SQLite 索引查归属与 FSEvents 白名单路由（`d2d13d4`, `cdb903f`, `4dd899b`），以及单遍 BFS `EnumerateTreeSinglePassMac` + `dir_snapshot` 快照加速（`8fbe71b`）。
4. **桌面 UI 交互修复与原生桥接**：单库筛选持久化、`#sideImg` 原生 `kokomiGridDrag`、筛选退回位置保持与文案本地化（`3834d30`）。
5. **QCE 档位二引擎、双号隔离与桥接修复**：流式 JSON/JSONL 解析与准确回复归属、12 位号支持（`8586544`）、双号 `self_uin` 状态隔离与存储防线（`4ca6c50`）、桥接游标直拉与事务性重洗（`702cecd`）、批量重洗重建延后与 NTQQ `null` 元素判空 / `500` 分页 Keep-Alive / 窗口截断重洗（`20d2d68`, `40c1643`, `54e96d1`）。
6. **时间线校准与发布级验证加固**：跨月截断与首发同源（`f1cca58`）、`--release` / `--keyboard` / 10k 基准实测补盲及终审稳健性加固（`ab0da8f`, `b5f08a4`）。

### 原已拍板决策摘要（留档备查）：

1. **`ai_only` 方案 A**：全库统一入库 + SQLite 按需分页，恢复小番茄混淆图、动图与压缩图找原图，对齐 `SimGlobal`。
2. **纳入 `nt_data/File` 与 `dataline` 扫描**，并原生支持 `qq_all` 与自定义 `qq_multi` 子集。
3. **QCE 档位二升级 + 历史重洗**：本地桥接按 `msgSeq`/`msgId` 直拉为主、>25 MB 流式导出兜底，按 `2026-08-01` 窗口截断并保留 8 月前老档案；**放弃好友私聊同步**（`include_friends: false`）。
4. **退出筛选保持位置**：恢复进入前页码、滚动位置与选中图；空格看图快捷键暂缓；不装额外自动卡关 Hooks。
