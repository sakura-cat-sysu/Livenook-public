# Livenook · Windows 11 x64

Livenook Windows 移植版基于 **C# / .NET 10 + WinUI 3 + LibVLCSharp / libVLC 3.0.24**，复用同一套五平台 Python 后端（`work/src/`），支持 **抖音、虎牙、斗鱼、哔哩哔哩、快手** 原生观看、FLV 临时回看、原生实时聊天、滚动弹幕、跨平台收藏夹开播检测与可选官方扫码登录。

## 运行要求与发行形态

- **系统要求**：Windows 11 x64（兼容 Windows 10 19041+ x64）。
- **零外部依赖**：发行版采用 **Unpackaged + 自包含部署**，内置 .NET 10 运行时、Windows App SDK、libVLC 3.0.24 与独立嵌入式 CPython 3.14 运行时，用户机器无需预装 Python、.NET 或 VLC。
- **两种安装方式**：
  1. **便携 ZIP 包**（`Livenook-1.0.0-win-x64-portable.zip`）：解压到任意目录后直接双击 `Livenook.exe`。
  2. **每用户安装器**（`Livenook-1.0.0-win-x64-setup.exe`，由 `windows/build/Livenook.iss` 生成）：默认安装至 `%LOCALAPPDATA%\Programs\Livenook`，无需管理员权限 / UAC。

本地构建的安装器和主程序没有发布者签名。下载后请确认来源，并使用 PowerShell 的 `Get-FileHash -Algorithm SHA256` 核对文件与同一批构建提供的校验值。若系统策略阻止运行，请保留安全设置。

## 用户数据与隐私说明

- **数据目录**：`%LOCALAPPDATA%\Livenook\`
  - `收藏夹.json`：跨平台收藏夹（与 macOS 版 JSON 结构兼容；任一条记录缺少必填字段或地址无效时，会停止加载并阻止覆写原文件）。
  - `弹幕设置.json`：滚动弹幕开关、不透明度、字号、区域、速度、密度、3 秒去重与关键词屏蔽设置。
  - `播放器设置.json` 保存音量、静音状态、普通窗口和小窗各自的位置与大小，以及普通窗口是否最大化。重新启动时打开普通窗口，切换到小窗后恢复上次的小窗布局。
  - `accounts\auth-bili.dat` / `accounts\auth-douyu.dat`：仅在用户主动通过官方二维码扫码登录哔哩哔哩或斗鱼时生成，使用 Windows **DPAPI (`CurrentUser`)** 加密存储，磁盘不保存明文 Cookie，且绝不读取本机浏览器 Cookie。保存或清除失败时会提示重试，账号菜单保留上一次成功保存的状态。
- **临时回看缓存**：仅在播放期间创建于 `%TEMP%\livenook-live-<id>`，切房、停止或退出应用时自动清理，不提供永久录屏或下载功能。

## 播放与网络恢复

- 哔哩哔哩和斗鱼可在首条可用线路通过验证后开始播放，其他画质随后补齐。手选画质只尝试指定档位，取源失败保留原有播放。手动「刷新」仍会刷新聊天，并允许平台回退到可用档位。
- 首条线路响应慢时，播放器会尝试同档备用线路。平台提供可比较的同档、同编码、同分辨率和同帧率线路时，优先选择较低码率。持续可用带宽低于实际码率时仍可能卡顿。
- 网络短暂中断后，播放器会根据数据到达速度补充缓冲，可能增加少量直播延迟。支持回看的房间可点「回到直播」。断流自动重试最多三次，手选画质保持不变。自动恢复不会刷新聊天。确认下播后保留已有回看缓存。

## 播放控制栏

普通窗口播放时，将鼠标移入视频区可显示房间信息和播放控制栏，移出视频区后淡出。拖动滑块、使用键盘操作控件或打开播放菜单时保持显示。视频右上方可以切换小窗和收展侧栏。普通窗口标题栏显示当前视频分辨率，点击最小化按钮左侧的图钉可切换窗口置顶。

底部单行控制栏提供暂停、刷新、回到直播、弹幕、画质、音量和全屏。支持回看时，拖动上方进度条可以回看，悬停在进度条或播放位置可查看可回看时长。窄窗口可从「…」打开刷新、回到直播和音量滑块。小窗底部可暂停、刷新、切换弹幕、静音和调节音量，点击右上角的小窗按钮返回普通窗口。

暂停时，画面上的弹幕停在原位，侧栏继续接收消息。继续播放后，原有弹幕恢复移动。如果暂停后落后于直播，回到直播后才会显示新的实时弹幕。主动跳转回看时，画面上的弹幕会隐藏。

侧栏顶行从左到右是平台、收藏夹和账号菜单。输入框右侧的粘贴按钮可填入直播链接，星标可收藏或编辑输入框中的直播间。确认平台后点击「播放」。可用时，「实时聊天」标题右侧会显示重连聊天和在浏览器打开当前直播间的图标。

还没有消息时，聊天区会显示连接状态。看到「等待第一条消息」表示已连接。聊天断开后可以单独重连，不改变播放位置和画质。

聊天在底部时，退出全屏、退出小窗或重新展开侧栏后会继续跟随最新消息。上翻阅读或选中文字时，新消息不会把你拉回底部。点击「↓ N 条新消息」可恢复自动跟随。

控制栏、侧栏和提示支持在过渡中反向切换。拖动回看进度或音量时，滑块直接跟随操作。在 Windows 设置中关闭「动画效果」后，界面会直接切换状态。视频播放和滚动弹幕仍由各自的播放设置控制。

在收藏夹中点击主播右侧的「…」编辑收藏。标题下方显示平台和主播名，未获取到主播名时只显示平台。分享短链接解析成功后，新收藏使用正式房间地址。输入的短链接已收藏时，星标和 `Ctrl + D` 会编辑原记录。

点击弹幕开关旁的调节图标，设置面板会在该图标正上方打开。点击「恢复默认」会立即重置弹幕设置并清空屏蔽词。

## Windows 快捷键

| 快捷键 | 功能 |
| --- | --- |
| `Ctrl + L` | 聚焦并全选直播间输入框（自动退出小窗并展开侧栏） |
| `Ctrl + D` | 收藏或编辑当前输入框中的直播间 |
| `Ctrl + R` | 刷新当前直播流 |
| `Ctrl + B` | 收起或展开侧栏。在小窗中按下会返回普通窗口并展开侧栏 |
| `Ctrl + ]` | 支持回看时回到直播，直播结束后跳到缓存末尾 |
| `Ctrl + Shift + P` | 切换无边框置顶小窗模式（初始大小 560×315，悬停显控、拖画面移动） |
| `Ctrl + Shift + D` | 开关画面滚动弹幕 |
| `F11` / 双击画面 | 进入或退出全屏（全屏静止 2.5 秒自动隐藏控制栏与光标） |
| `Esc` | 退出全屏或退出小窗模式 |
| `Space` | 暂停 / 继续播放（输入控件获得焦点时自动避让） |
| `←` / `→` | FLV 回看快退 / 快进 10 秒 |
| `↑` / `↓` | 音量 +5% / -5% |
| `M` | 静音 / 取消静音 |

## Windows 代码结构

平台顺序、进程消息和状态约定见[架构与协议](../docs/架构与协议.md)。修改共享行为时按[开发规范](../docs/开发规范.md)核对两端。Windows 界面通过 Core 接口使用 Platform 提供的实现。

| 目录 | 职责与入口 |
| --- | --- |
| `App/` | `MainWindow.xaml` 和样式资源定义布局。`MainWindow.xaml.cs` 组装窗口并同步控件，`MainWindow.*.cs` 按窗口模式、聊天与弹幕、收藏、账号、弹窗拆分。所有弹窗共用 `ShowModalDialogAsync`。 |
| `Core/Session/` | `RoomSessionController.cs` 管理输入、房间生命周期与事件分发。`.Playback.cs` 管理解码状态、音量和回看，`.Quality.cs` 管理刷新、画质和登录联动。换房后检查 `SessionId`，同房切流后还要检查 `MediaId`。 |
| `Core/Media/` | `BoundedByteQueue` 连接命名管道与 VLC 读取回调。`RebufferPolicy` 根据到达速度和空队列等待时间控制恢复缓冲，结束时排空，取消时立即唤醒。 |
| `Core/Danmaku/` | `DanmakuConfig.cs` 处理设置与存储，`DanmakuFilter.cs` 处理过滤与排队，`DanmakuEngine.cs` 负责轨道调度和位置计算。 |
| `Core/` 其他模块 | `RoomLink` 解析地址，`Protocol` 处理消息，`Chat` 管理聊天缓冲，`Favorites` 和 `Auth` 各自管理查询和扫码流程。设置读取失败可回退默认值，收藏读取失败必须阻止覆盖。 |
| `Platform/` | `PythonHost.cs` 分别启动播放、开播状态和扫码子进程。媒体通过本机命名管道进入 `PipeMediaInput`，停止时先取消读取，再由 `VlcPlayback` 串行停止播放器。账号凭据由 `DpapiAccountStore` 保存。 |
| `Tests/` 与 `build/` | xUnit 测试、协议样本和合成媒体放在 `Tests/`。运行时、离线检查和打包脚本放在 `build/`。 |

共享 Python 源码位于 [work/src](../work/src/)。仅修改脚本时，可用 `build-python-runtime.ps1 -SyncScriptsOnly` 同步到现有开发运行时。依赖变更时重新构建运行时。不要直接编辑 `bin/`、`obj/`、`build/staging/` 或 `build/out/` 中的副本。

## 开发者构建与测试

以下命令从仓库根目录执行。

### 1. 环境准备

- .NET 10 SDK（x64）
- 本地 Python 3.14（仅首次构建嵌入式运行时下载/解包锁定 wheel 时需要）
- 可选：Inno Setup 6（仅生成 `.exe` 安装器时需要）

### 2. 构建嵌入式 Python 运行时与运行测试

```powershell
# 构建独立嵌入式 Python 3.14 运行时到 windows\build\staging\python-runtime
.\windows\build\build-python-runtime.ps1

# 编译解决方案与运行全部纯 C# / DPAPI / QRCoder / PythonHost 单元测试
dotnet build windows\Livenook.sln -p:Platform=x64
dotnet test windows\Tests\Livenook.Tests.csproj --no-build -p:Platform=x64

# 跨语言契约与共享 Python 回归检查
.\windows\build\staging\python-runtime\python.exe -I -B -S -u -X utf8 work\build\check_contracts.py
.\windows\build\staging\python-runtime\python.exe -I -B -S -u -X utf8 work\build\checkinputs26.py
```

从 ZIP 解压时可逐项运行上面的命令。若当前目录是 Git 工作区且已有开发运行时，也可用 `windows\build\run-p0-checks.ps1` 执行上述检查及命名管道、缓存、聊天解码和 Git 差异检查。构建与测试需要的依赖已还原时，可在 `dotnet build` 后加 `--no-restore` 避免再次还原。

发行验收时再用 PowerShell 7 运行 `./windows/build/check-release.ps1 -Rounds 3`。脚本重新生成便携 ZIP 和校验文件，逐文件验证解压内容，使用包内 Python、播放器和 libVLC 测试 FLV 与 TS。完成后在 `windows/build/out/` 取包。指标含义和桌面实测步骤见[双端验收](../docs/双端验收.md)。

构建或同步内嵌 Python 时会清理 `vendor\bin` 下由 pip 生成的 EXE 启动器，避免携带构建机的 Python 路径。离线检查和发布脚本都会检查这一目录。覆盖安装原版 1.0.0 时，安装程序会按文件名移除旧版的 8 个启动器。

修改共享 Python 脚本后先运行 `windows\build\build-python-runtime.ps1 -SyncScriptsOnly` 更新开发运行时。播放回归还应验证快速切房、切换画质失败、短时间断网后恢复、限速时暂停和回看，以及长时间播放后的缓存上限。比较同一房间和档位的首帧耗时、卡顿时间、接收流量和内存占用。分别记录网络条件及是否实际切换线路。

窗口相关改动还需手动检查普通窗口、窄窗口、小窗和全屏之间的切换，核对控件显隐、快捷键和侧栏恢复。用模拟消息填满聊天区，分别在全屏时保持侧栏隐藏、按 `Ctrl + B` 展开侧栏，继续接收多行消息后退出全屏。原先在底部时应能看到最新一条，上翻或选中文字时应保留阅读位置和未读提示。真实房间播放和扫码登录需单独验证。

检查动效时，在播放中快速移入、移出画面，连续收展侧栏，并在收起途中按 `Ctrl + L`。控制栏应跟随最后一次操作，输入框应立即获得焦点。全屏自动隐藏期间移动鼠标或退出全屏，确认光标恢复、按钮可点。切换弹幕设置选项后调整窗口宽度，选中背景应与文字对齐。关闭系统动画后重复上述操作，核对最终布局、焦点和聊天位置一致。

### 3. 一键打包自包含发行版

```powershell
.\windows\build\publish-windows.ps1 -Version 1.0.0
```

产物输出在 `windows/build/out/`（已被 `.gitignore` 忽略）：
- `Livenook-win-x64\`：完整自包含应用目录（直接双击 `Livenook.exe`）
- `Livenook-1.0.0-win-x64-portable.zip`：便携压缩包
- `Livenook-1.0.0-win-x64-setup.exe`（本机已安装 Inno Setup 6 时自动生成）
- `SHA256SUMS.txt`：发行包 SHA-256 校验值

可用 `-IsccExe` 指定 Inno Setup 6 编译器路径。手动触发的 Windows 工作流使用经 SHA-256 校验的 Inno Setup 6.7.4。它会在临时主机上用 `check-release.ps1 -TestInstaller` 测试默认安装目录、开始菜单、覆盖安装、已安装的 Python 与 VLC 播放、卸载和用户数据保留。工作流通过后，在构建产物中保留 EXE、便携 ZIP 和校验文件 7 天。

## 授权

应用源码与 Real-URL 适配代码遵循 [GPL v2](../LICENSE)。第三方组件保留各自许可，详见 [NOTICE-windows.txt](build/NOTICE-windows.txt)。
