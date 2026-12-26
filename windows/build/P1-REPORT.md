# P1 实机验证报告与架构放行结论

> 本报告记录提交 `936eb3b` 的历史验证。下文的复现命令和测试按钮仅适用于当时的窗口。自 `7579e24` 起，应用已移除 `--p1-verify` 入口，当前版本的构建与检查步骤见 [Windows 使用说明](../README.md)。

## 1. 结论（架构放行门禁）

- **结论**：**通过 — 锁定 WinUI 3 技术路线，继续推进 P2（无需切换 WPF 备选方案）。**
- **锁定播放组件版本**：
  - `Microsoft.WindowsAppSDK 1.8.260921001`（Unpackaged + `WindowsAppSDKSelfContained=true`）
  - `Microsoft.Windows.SDK.BuildTools.MSIX 1.7.261119100`（`PrivateAssets=all`，支持无 Visual Studio 纯 `.NET 10 CLI` 零警告构建）
  - `LibVLCSharp.WinUI 3.10.2`（内含核心 API 与 `LibVLCSharp.Platforms.Windows.VideoView`，原生提供 `net10.0-windows10.0.19041` 目标，无需额外单独引用 `LibVLCSharp`）
  - `VideoLAN.LibVLC.Windows 3.0.24`（与 macOS 端 `libVLC 3.0.24` 版本一致）
  - `pywin32 312`（用于 `cp314-win_amd64` 命名管道服务端重叠 I/O）

## 2. 实机测试环境

- **系统**：Windows 11 x64（`10.0.26200.0`）
- **显卡与驱动**：NVIDIA GeForce RTX 5060 Laptop GPU（`32.0.15.9191`）、Intel(R) UHD Graphics（`32.0.101.7088`）
- **显示器与缩放**：单屏 `2560×1440`，`RasterizationScale = 1.0`（100% DPI）
- **运行时**：`.NET 10.0.405` SDK（`10.0.16` Runtime）、官方 CPython `3.14.6` x64（隔离 `.venv` + `pywin32 312`）
- **复现命令**：`powershell -NoProfile -ExecutionPolicy Bypass -File windows\build\run-p1-verify.ps1`

## 3. 实测数据（T02 / T03）

### P1.1 & P1.2 媒体解码与管道传输（T02）

| 用例 | 传输路径 | 首帧耗时 | 解码尺寸 | 音轨数 | 管道读取 / 交付 | 结果 |
| --- | --- | --- | --- | --- | --- | --- |
| `P1.1-Direct-FLV` | libVLC 直开本地 FLV | 616.8 ms | `640×360` | 2 | — | 通过 |
| `P1.1-Direct-TS` | libVLC 直开本地 TS | 302.9 ms | `640×360` | 2 | — | 通过 |
| `P1.2-Pipe-FLV` | `pywin32` 命名管道 → `PipeMediaInput` | 509.1 ms | `640×360` | 2 | 765,334 B / 765,334 B | 通过 |
| `P1.2-Pipe-TS` | `pywin32` 命名管道 → `PipeMediaInput` | 1,037.7 ms | `640×360` | 2 | 840,872 B / 840,872 B | 通过 |
| `P1.2-Corrupt-Header` | 注入 HTML 伪媒体头 | — | `0×0`（`Ended`） | 0 | — | 通过（不误报首帧） |

实拍截图（`PrintWindow(..., PW_RENDERFULLCONTENT)` 仅抓取 Livenook 自身合成画面）已人工核对：FLV（`00:00:00.500`）与 TS（`00:00:00.267`）画面时钟均清晰推进，`Microsoft.UI.Composition` 滚动文字、半透明提示胶囊与控制栏叠层无黑框、无闪烁、无空域穿透异常。

### P1.3 叠层穿透与窗口模式切换

| 模式 | 像素尺寸 | 视频区域 | 弹幕/提示穿透 | 按钮命中 | 结果 |
| --- | --- | --- | --- | --- | --- |
| `Normal` | `1100×680` | `1084×641` | `overlayIntercepted=false` | `buttonHit=true` | 通过 |
| `Fullscreen` | `2560×1440` | `2560×1440` | `overlayIntercepted=false` | `buttonHit=true` | 通过 |
| `CompactOverlayMini` | `560×315` | `544×276`（保留系统标题栏 ~39px） | `overlayIntercepted=false` | `buttonHit=true` | 通过 |
| `BorderlessTopMostMini` | `560×315` | `544×307`（无标题栏置顶浮窗） | `overlayIntercepted=false` | `buttonHit=true` | 通过（推荐 P5 小窗实现） |
| `Normal`（恢复） | `1100×680` | `1084×672` | `overlayIntercepted=false` | `buttonHit=true` | 通过 |

### P1.4 取消顺序与 20 次压测（T03）

| 场景 | 关键观测值 | 停止耗时 | `Cancel→Read` 退出 | 结果 |
| --- | --- | --- | --- | --- |
| 连接中取消（未就绪管道） | 未建立连接即返回 | 5.5 ms | — | 通过 |
| 读空取消（`infinite-wait`） | `MediaInput.Read` 阻塞中立即返回 `-1` | 23.5 ms | 8.5 ms | 通过 |
| 写满暂停取消（64 KB 缓冲 + 200 轮 TS） | `buffered=65,536 B`（100% 满载），`pipeRead=17,327,512 B` | 1,585.5 ms | 0 ms | 通过 |
| 暂停写入（`pause-write`） | 写入暂停态正常中止 | 21.5 ms | — | 通过 |
| 提前断开（`early-disconnect`） | 上游断管不卡死 | 776.3 ms | — | 通过 |
| 连续 20 次播放/切流/停止压测 | 句柄序列 `1411..1426`（终值 `1417`，前后半程均值差 `+3.6`），孤儿进程 `0` | 均值 685.7 ms / 峰值 1,315.8 ms | 峰值 12.7 ms | 通过（远低于 3,000 ms 目标） |

## 4. 关键技术发现（供 P2 / P5 直接复用）

1. **`pywin32` `ConnectNamedPipe` 异步返回值**：带 `OVERLAPPED` 调用 `win32pipe.ConnectNamedPipe(handle, ov)` 挂起时返回整型 `997`（`ERROR_IO_PENDING`）而不抛异常；必须显式判定 `rc == ERROR_IO_PENDING` 后进入 `WaitForMultipleObjects` + `CancelIoEx` + `GetOverlappedResult(..., True)` 排空缓冲。
2. **防死锁关停顺序已验证**：`VlcPlayback` 先递增代次并调用 `PipeMediaInput.Cancel()` 唤醒阻塞中的 `Read()` 返回 `-1`，再进入串行锁执行 `MediaPlayer.Stop()` 与资源释放，20 次连续压测无一次卡死。
3. **小窗方案选型**：`BorderlessTopMostMini`（`OverlappedPresenter` 的 `SetBorderAndTitleBar(true, false)` + `IsAlwaysOnTop=true`）无 `CompactOverlay` 的系统标题栏占位，精确达到 560×315 逻辑像素，且切换模式期间视频不中断，建议 P5 采用该模式实现精简小窗。
4. **单程序集注意**：`LibVLCSharp.WinUI 3.10.2` 与 `LibVLCSharp 3.10.2` 均产出 `LibVLCSharp.dll`，`Platform` 与 `App` 统一引用 `LibVLCSharp.WinUI 3.10.2` + `Microsoft.WindowsAppSDK 1.8.260921001` 避免程序集与 PRI 冲突。

## 5. 未验证项与后续关注

- **多屏不同 DPI 缩放跨屏拖动**：当前测试机为单屏 `2560×1440`（100% 缩放），未实测 150%/200% 及跨不同缩放显示器拖动；留待 P5 窗口交互与 T08 在多缩放环境下补测。
- **人耳外放声音抽检**：自动化校验已验证 `AudioTrackCount == 2`（含禁用轨与 48 kHz AAC 立体声轨）且未报错，自动流程运行时设为静音以免打扰桌面，可随时不带 `--p1-verify` 直接启动 `Livenook.exe` 点击「管道 FLV / 管道 TS」听取 440 Hz 测试音。
