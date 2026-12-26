# P0 媒体测试样片说明与校验清单

本目录存放用于 Windows P1/P4 媒体管线、首帧解码、FLV 回看与 TS 直通验证的自生成合法短样片。所有样片均由 FFmpeg `lavfi` 内置合成源（`testsrc2` 带内置帧计数与时钟 + `sine` 440 Hz 立体声音频）生成，无外部版权素材。

## 复现命令

在仓库根目录执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File windows\build\generate-media-fixtures.ps1
```

生成工具：`FFmpeg 9.1`（`Gyan.FFmpeg`，x64）。

## 样片规格与校验值

| 文件名 | 容器 | 视频编码与参数 | 音频编码与参数 | 时长 | 体积（字节） | SHA-256 |
| --- | --- | --- | --- | --- | --- | --- |
| `sample-h264-aac.flv` | FLV (`FLV\x01\x05`) | H.264 Main / yuv420p / 640×360 / 30 fps / GOP=30（每秒关键帧） / 400 kbps | AAC-LC / 48 kHz / 2 ch / 96 kbps | 6.067 s | 382,667 | `676d823ebb28d07158ed9cea1baed97cddbe057dd5e8ce88fae93bc624c319b2` |
| `sample-h264-aac.ts` | MPEG-TS (`0x47`@0,188) | H.264 Main / yuv420p / 640×360 / 30 fps / GOP=30 / 400 kbps | AAC-LC / 48 kHz / 2 ch / 96 kbps | 6.021 s | 431,272 | `eaf001beac2823984863838b31619afa82d91fb2b76ae5f00a2c6c6c8d9950c4` |

完整校验值同时保存在同目录 [SHA256SUMS.txt](SHA256SUMS.txt)，并由 `MediaFixtureTests` 在 `dotnet test` 中自动校验文件头与哈希。
