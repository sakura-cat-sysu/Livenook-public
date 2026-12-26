<img src="work/src/Assets/AppIcon.png" width="96" height="96" alt="Livenook 应用图标">

# Livenook v1.0.0 · macOS 与 Windows

Livenook 是面向 macOS（Apple Silicon）和 Windows（x64）的原生桌面直播播放器，支持 **抖音、虎牙、斗鱼、哔哩哔哩、快手** 五大平台。默认免登录、无网页内嵌，即可观看高清直播、实时聊天与画面滚动弹幕，并支持 FLV 临时回看、断流自动重连、精简小窗模式与收藏夹开播检测。

## [下载最新版 Livenook](https://github.com/sakura-cat-sysu/Livenook-public/releases/latest)

| 系统 | 安装版（推荐） | 便携版 |
| --- | --- | --- |
| macOS 14 及以上，Apple Silicon（M 系列） | **[下载 DMG](https://github.com/sakura-cat-sysu/Livenook-public/releases/download/v1.0.0/Livenook-1.0.0-arm64.dmg)** | [下载 ZIP](https://github.com/sakura-cat-sysu/Livenook-public/releases/download/v1.0.0/Livenook-1.0.0-arm64.zip) |
| Windows 11 x64 或 Windows 10 x64（内部版本 19041 及以上） | **[下载 EXE](https://github.com/sakura-cat-sysu/Livenook-public/releases/download/v1.0.0/Livenook-1.0.0-win-x64-setup.exe)** | [下载 ZIP](https://github.com/sakura-cat-sysu/Livenook-public/releases/download/v1.0.0/Livenook-1.0.0-win-x64-portable.zip) |

[macOS 使用说明](docs/使用说明.md) · [Windows 使用与构建](windows/README.md) · [架构与协议](docs/架构与协议.md) · [开发规范](docs/开发规范.md) · [AI 开发约定](AGENTS.md)

源码包包含两个客户端、共享 Python 后端和离线测试。自行编译请查看 [macOS 构建与离线测试](#构建与离线测试) 或 [Windows 开发者构建与测试](windows/README.md#开发者构建与测试)。

## 主要特性

- **五平台一站观看**：支持抖音、虎牙、斗鱼、哔哩哔哩、快手；粘贴完整网址自动切换平台，裸房间号按所选平台解析。
- 播放器支持**快速开播与自动选线**，在哔哩哔哩和斗鱼可先播放通过验证的画质，再补齐其他档位。首条线路响应慢时会尝试同档备用线路。
- **完整画质与可选扫码解锁**：抖音、虎牙、快手免登录可选全部可用画质；哔哩哔哩与斗鱼支持通过官方二维码可选扫码登录解锁高画质（凭据仅存 macOS 系统钥匙串，随时可退出清除，绝不读取浏览器 Cookie）。
- **原生实时聊天**：五个平台均直接走纯 Python 原生协议，无需后台网页；支持上翻防抖动阅读、未读计数与一键回底，哔哩哔哩登录后自动展示真实发言昵称。
- **画面滚动弹幕**：默认开启、鼠标穿透的原生 `CALayer` 滚动弹幕，支持不透明度、显示区域、字号、实时调速、密度、3 秒刷屏去重与屏蔽关键词（仅屏蔽弹幕，聊天区保留），回看自动隐藏、暂停同步暂停。
- **临时回看与稳定播放**：FLV 直播自动缓存最近 30 分钟 / 1 GB，支持进度条拖动与 `←/→` 快退快进 10 秒；网络波动断流自动退避重连并保留回看缓存，主播下播自动停止重连。
- **精简小窗与全屏体验**：支持置顶小窗模式（悬停显示控制栏与红绿灯、移出完全隐身、直接拖动画面）和纯视频全屏，记住音量与静音设置，画面上方提供轻提示反馈。
- **跨平台收藏夹**：五平台共用收藏夹并支持自动检测开播状态（直播中自动置顶、区分未开播 / 轮播中 / 未知）。

## 安装与使用

### macOS

- 打开 **`Livenook-1.0.0-arm64.dmg`**，按箭头将左侧应用拖到右侧的“应用程序”，复制完成后推出磁盘映像。也可完整解压 ZIP 后打开 `Livenook.app`。本机构建使用临时签名，未经 Apple 公证。

首次打开提示与操作方法见 [macOS 使用说明](docs/使用说明.md#安装与首次打开)。

### Windows

运行 `Livenook-1.0.0-win-x64-setup.exe` 安装到当前用户目录，或完整解压 `Livenook-1.0.0-win-x64-portable.zip` 后打开 `Livenook.exe`。两种方式均已内置所需运行环境。详细步骤见 [Windows 安装说明](windows/README.md#运行要求与发行形态)。

## 开发与构建

macOS 客户端由 Swift 和 AppKit 负责窗口、原生聊天、弹幕与播放控制，libVLC 解码视频，Python 负责房间解析、五平台实时聊天订阅、可选扫码登录和回看缓存。源码位于 `work/src`，测试和构建脚本位于 `work/build`。

开发前先读 [架构与协议](docs/架构与协议.md) 和 [开发规范](docs/开发规范.md)。AI 工具共用根目录的 [AGENTS.md](AGENTS.md)。[Claude Code](CLAUDE.md) 和 [Gemini CLI](GEMINI.md) 的入口导入该文件，[Cursor](.cursor/rules/project.mdc) 和 [GitHub Copilot](.github/copilot-instructions.md) 的项目规则也指向这里。

### 构建与离线测试

Windows 构建步骤见 [Windows 开发者构建与测试](windows/README.md#开发者构建与测试)。

在 Apple Silicon Mac 上安装支持本项目 Swift 源码和 SDK 的 Xcode 工具链，从仓库根目录执行。首次构建通过 HTTPS 下载固定版本的运行时和依赖，逐个校验 SHA-256，缓存到 `work/build/cache/`。

```bash
bash work/build/release.sh
```

正式版位于 `work/release/Livenook.app`。需要本地发行 DMG 和 ZIP 时，可直接运行以下命令。脚本重建应用，核对解压和模拟安装后的内容、签名和内置环境，在同目录写入两份发行包和校验文件。首次打包还会下载两项仅用于设置 Finder 布局的工具。

```bash
bash work/build/package.sh
(cd work/release && shasum -a 256 -c SHA256SUMS)
```

使用独立 QA 应用进行离线测试。准备好缓存后，设置 `LIVENOOK_OFFLINE=1` 可禁止构建下载。缓存缺失时请先联网运行一次构建。校验值不匹配时构建会停止，检查文件来源后单独移走损坏的缓存文件再重试。

```bash
LIVENOOK_OFFLINE=1 bash work/build/roomsqa.sh
python=work/integrated/Livenook.app/Contents/Resources/python/bin/python3.14
"$python" -I -B -S work/build/check_contracts.py
"$python" -I -B -S work/build/checkinputs26.py
"$python" -I -B -S work/build/local_checks.py
xcrun swift-format lint --strict work/src/main.swift work/src/[[:upper:]]*.swift
work/integrated/Livenook.app/Contents/MacOS/Livenook
```

最后一行需要图形会话，无参数运行时使用合成数据和独立收藏夹。更多检查及依赖更新方法见[开发规范](docs/开发规范.md#验证)。

发行前可按[双端验收清单](docs/双端验收.md)运行两端的打包回归、FLV 和 TS 样片测试，再逐平台核对实际播放与聊天。

## 授权

应用源码与 Real-URL 适配代码采用 [GPL v2](LICENSE)。第三方组件保留各自许可，详见 [NOTICE](work/src/NOTICE.txt)。
