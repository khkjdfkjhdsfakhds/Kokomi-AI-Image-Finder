# macOS 使用说明

Apple Silicon Mac，macOS 14 Sonoma 或更新版本。[.NET 10 系统支持说明](https://learn.microsoft.com/zh-cn/dotnet/core/install/macos)

## 打开应用

将 `Kokomi-AI-Image-Finder.app` 放进「应用程序」并双击。应用会在独立窗口中打开，可从 Dock 或 `⌘Tab` 切回。关闭窗口（红色按钮或 `⌘W`）后，后台继续扫描和监听。点 Dock 图标、再次打开应用，或选择菜单栏图标的「显示主窗口」，可回到原窗口。窗口大小和位置会记住。

菜单栏还提供「在浏览器中打开」「打开数据目录」「退出程序」。`⌘R` 重新载入界面，`⌘Q` 退出窗口和后台。

配置、SQLite 图库索引（`tiefsee_filter_cache.sqlite` 及其 `-wal`/`-shm`）、图片和来源档案（`image_sources.tsv`）、缩略图、星标、相似图指纹、QCE 同步状态和日志保存在 `~/Library/Application Support/Kokomi-AI-Image-Finder`（旧版 `tiefsee_filter_cache.jsonl` 在首次迁移入 SQLite 后即废弃，不再更新）。更新时先从菜单栏退出，再替换应用包。需要备份时，退出后备份数据目录。

## 图库与看图

- 第一次打开可选单个 QQ 账号的聊天图片、「全部 QQ 账号」（将本机多个 QQ 账号的 `nt_data/Pic` 合并展示、按账号筛选并跨号去重），或任意图片文件夹。「已有图库」可以切换扫描过的目录，浏览器会记住各图库的筛选和选中图片。
- 启动时先载入 SQLite 缓存，再在后台核对文件变化。升级后各图库继续使用原来保存的来源。没有保存过来源的图库默认显示「有元数据」，日期分组默认关闭。可从「选项」切换「只看 AI 图」或从来源下拉切换，切换来源无需重扫。
- 图片时间优先采用 QCE 聊天记录里的实际发送时间；尚无记录时，对 QQ 月份目录图片尝试按目录月份纠正，再回退到文件修改时间。
- 双击图片或按 Enter 打开大图。滚轮缩放，拖动平移，方向键翻页。可以把 Finder 或 QQ 里的图片拖进窗口看参数，也可以从独立窗口、Chrome 或 Edge 的网格拖出带参数的原图（小番茄混淆图拖出时使用还原后的 PNG，独立窗口右侧预览图也支持拖出）。
- 独立窗口把导出的带参数 PNG、ComfyUI 工作流和还原图保存到「下载」，同名文件会加编号。外部网页会用系统默认浏览器打开。
- 「绑定看图应用」可选 Preview、Pixea、XnView MP、LilyView、Phoenix Slides、qView 或其他 `.app`。默认使用「预览」。要在同一个预览窗口翻看一组图片，可在「预览 → 设置 → 图像」选择将同组文件在同一个窗口打开。[Apple 的预览窗口说明](https://support.apple.com/en-ae/guide/preview/prvw1085/mac)
- 翻看队列按当前顺序创建，退出时清理。卷不支持硬链接时最多复制 300 张。硬链接与原图共享内容，外部看图应用对硬链接的原地编辑可能影响原图。
- Finder 定位、图片复制和应用选择使用 macOS 原生接口。复制图片会同时提供文件 URL 和 PNG。用于粘贴的小番茄临时文件会在下次启动时清理。

## v2.0 功能

- 「显示」菜单可调整图片堆叠、按日分组和页面布局。相同的图可跨图库展开查看，缺参数时可从另一份借用。可按同提示词比较种子、步数和尺寸，星标也可按图库浏览。
- 删除需要在 4 秒内点第二次。图片进入临时回收站，默认保留 24 小时。可从来源下拉进入回收站还原或清空。磁盘离线或文件与原记录不符时，页面会提示清理受阻。
- 从「选项 → 手机访问」开启配对，用同一 Wi-Fi 下的手机扫码或输入六位配对码。手机发出配对请求时，菜单栏宿主可唤起主窗口显示配对码。连接走局域网 HTTP，请在可信网络使用。
- 「导入到 Takoma」先复制图片，再通过 AppleScript 切到浏览器中的 Takoma，或打开页面。根据提示按 `⌘V` 粘贴。macOS 可能询问自动化权限。「选项 → 登录时启动」由当前用户的 LaunchAgent 管理。临时构建无法覆盖正式安装的启动项。

### SQLite v2 升级与回退

升级前先退出应用并备份数据目录。成功迁移已有数据库后，同目录会保留 `tiefsee_filter_cache.sqlite.pre-v2.bak`。如需回退到 v1.44，退出 v2.0，先把升级后的 SQLite 文件及同名 `-wal`、`-shm` 一起移到单独位置，再复制备份为 `tiefsee_filter_cache.sqlite`，最后启动旧版。v2.0 期间新增的索引和回收站状态保留在移出的数据库里。

## QQ 和 QCE

引导会检查 `~/Library/Containers/com.tencent.qq/Data` 和常见的 QQ 数据目录。遇到只提供内部目录名的 NTQQ 版本时，引导会显示容器账号。也可以手选同步到 Mac 的数据目录。

如果引导提示 macOS 阻止读取 QQ 容器，点「打开完全磁盘访问权限设置」，在「系统设置 → 隐私与安全性 → 完全磁盘访问权限」中添加并开启「扣扣米原图检索器」，然后退出并重新打开应用。

要使用 macOS QCE，请从 [QQ 聊天记录导出工具发布页](https://github.com/shuakami/qq-chat-exporter/releases)单独下载并安装官方 Apple Silicon 版本。检索器不会替你安装 QCE。首次手动启动前先完全退出普通桌面 QQ，因为 QCE 使用专用 QQ 副本，会与普通 QQ 共用登录名额和聊天数据。按官方说明在终端运行 QCE 目录里的 `./launcher-user.sh`，完成登录和 macOS 授权。

检索器会默认关闭「自动开关 QCE」实验功能。在此模式下，普通的「一键更新聊天记录」只会在 QCE 已经手动启动并在线时直接导出；但顶栏的半自动「一键增量同步」与弹窗内的「补拉缺失/断层群」仍可在你确认关闭普通 QQ 后临时启停 QCE 完成分片导出与补拉，结束后自动退出 QCE 并按设置重开普通 QQ。可以在「QCE 设置」中启用好友私聊导出（可选）、指定导出目录开启自动同步，或用「手动导入」选择 JSON、JSONL、HTML、TXT、CSV。归属精度取决于导出文件包含的字段；部分 HTML/TXT 导出只有昵称，适合用带发送者号码的 JSON 重导。当前版本的 QCE 多号配置与大文件限制见 [开发交接与问题台账](handoff/README.md)。

## 从源码构建与验证

构建需要 Apple Silicon Mac 上的 .NET 10 SDK、Xcode 命令行工具、Node.js 和 Python 3。从仓库根目录运行：

```sh
./scripts/build-macos.sh
```

应用包位于 `dist/Kokomi-AI-Image-Finder.app`。构建脚本检查内联 JavaScript、锁定依赖、生成图标并进行本地签名。包内附带后端运行时和依赖许可。发布检查只查看本 fork 的 Releases。自动检查可以在网页「快捷键说明」的更新区关闭。[macOS fork Releases](https://github.com/khkjdfkjhdsfakhds/Kokomi-AI-Image-Finder/releases)

构建脚本默认使用临时签名（`-`）。若希望多次重编更新后保留 macOS 的「完全磁盘访问权限」而无需每次重授，可通过环境变量传入本机已有签名证书（`KOKOMI_CODESIGN_IDENTITY="<证书 SHA-1 或名称>" ./scripts/build-macos.sh`），或在已被 Git 忽略的 `.codex-local/codesign-identity` 中写入证书 SHA-1；传入 `KOKOMI_CODESIGN_IDENTITY=-` 可强制改回临时签名。

验收还需要 Python 的 Pillow。可在独立虚拟环境中安装。运行：

```sh
python3 -m venv /tmp/kokomi-verify-venv
source /tmp/kokomi-verify-venv/bin/activate
python3 -m pip install Pillow
./scripts/verify-macos.sh
```

脚本使用临时用户目录、合成图片与聊天记录、隔离剪贴板、临时 APFS/FAT32 卷和独立浏览器配置。验证脚本会选用本机 Chrome 或 Edge，也可通过 `KOKOMI_CHROME` 指定 Chromium 可执行文件。

调试时可直接运行后端，使用 `--data-dir=绝对路径` 隔离数据，`--port=0` 选择空闲端口，`--no-browser` 关闭自动打开浏览器，`--dev` 优先读取当前目录的 `web/index.html`。完整验收脚本还会隔离用户目录，以免发现真实的 QQ 或 QCE 文件。应用包接受同样的参数。`--no-browser` 启动时仅运行后台，从 Dock 或菜单栏仍可打开主窗口。

`./scripts/verify-macos.sh` 默认验证独立窗口快捷键、生产包内嵌手机页和桌面与手机接口。也可分别验证指定的应用包。

```sh
python3 -u tests/app.py "$PWD/dist/Kokomi-AI-Image-Finder.app" --release
KOKOMI_BUILD_HOST_TESTING=1 ./scripts/build-macos.sh "$PWD/dist/host-test"
python3 -u tests/app.py "$PWD/dist/host-test/Kokomi-AI-Image-Finder.app" --keyboard
```

大库基准会在临时目录构建 v1.44 并创建 20 万多张合成图片。测试结束时清理临时目录。

```sh
python3 -u tests/v2_benchmark_200k.py dist/Kokomi-AI-Image-Finder.app/Contents/Resources/Backend/Kokomi.Backend
```

在 Windows 上可用 `powershell -ExecutionPolicy Bypass -File build.ps1 -BuildOnly -NoPause` 编译程序和安装包。程序在 `obj` 下，可传入 `--port=0`、`--data-dir=<临时目录>` 和 `--no-browser` 运行独立测试实例。

完整已知限制、待修复缺陷列表与测试盲区请参见 [开发交接与问题台账](handoff/README.md)。

### 独立窗口验证

```sh
KOKOMI_BUILD_HOST_TESTING=1 ./scripts/build-macos.sh "$PWD/dist/host-test"
KOKOMI_SKIP_BROWSER=1 python3 -u tests/app.py "$PWD/dist/host-test/Kokomi-AI-Image-Finder.app"
```

`tests/app.py` 的 `isolated_bundle` 和 `packaged` 可复用。测试用临时签名包与唯一 Launch Services 标识，以后台方式启动，并在核对宿主、后台和监听端口身份后访问 API。`host.javascript("return document.title;")` 在实际嵌入的页面中执行异步函数体。`host.control("state")` 可观察窗口状态。`host.control("status", action="quit")` 可通过菜单退出。

要单独验证下载、浏览器交接和拖放，用同一个测试包运行：

```sh
python3 -u tests/app-desktop.py "$PWD/dist/host-test/Kokomi-AI-Image-Finder.app"
```

桌面测试使用临时下载目录，在默认浏览器入口记录交接目标。拖出测试读取真实 AppKit 拖动会话提供的文件 URL，拖入测试以私有拖动剪贴板调用 WebKit。可以在命令末尾指定用例名称单独运行（包括可选的 `browser_drag` Chrome 拖放用例；完整验收中的 `tests/desktop.py` 已默认运行隔离的 Chrome 拖放测试）。

测试命令通过数据目录中的私有文件交换，不提供网络服务。只有显式编入测试入口的包，在符合要求的临时 HOME 内以 `--dev --host-test --port=0 --data-dir=…` 启动时，才启用此入口。

## 许可与反馈

原项目作者 **kokomichanchan**，负责需求、设计和测试。本 fork 保留 GPL-3.0。扣扣米形象图标及文档截图中的角色美术素材 仍归原作者，位于 GPL-3.0 授权范围之外。[许可证](../LICENSE) · [作者和第三方依赖说明](../NOTICE.md)

请在本 fork 的 Issues 反馈。日志位于数据目录中的 `运行日志.log`，应用会对 QQ 号码、群标识和 macOS 用户名打码。[macOS fork Issues](https://github.com/khkjdfkjhdsfakhds/Kokomi-AI-Image-Finder/issues)
