# HEVC 与 AV1 办公画面评估

2026-12-06 在 Windows 11 Home 26300、Intel Core Ultra 7 265K 和 Intel Graphics 32.0.101.9033 上验证。对照由本机 Media Foundation 能力探针与角色包 FFmpeg 9.1 编码实验组成。

## Media Foundation 注册与激活

探针按硬件 / 软件和编码 / 解码分别枚举并尝试激活。表格按「注册数 / 激活数」记录，激活成功仍需验证媒体类型协商和真实编码。Microsoft 将编解码器扩展列为可影响 Windows 解码可用性的组件，设备覆盖率需按实际机型测量。[MFT 枚举接口](https://learn.microsoft.com/en-us/windows/win32/api/mfapi/nf-mfapi-mftenumex) [Windows 编解码器扩展](https://support.microsoft.com/en-us/windows/apps/windowsmediaplayer/troubleshoot-windows-media-player-errors?id=8163)

| 编码 | 硬件编码 | 软件编码 | 硬件解码 | 软件解码 |
| --- | ---: | ---: | ---: | ---: |
| H.264 | 3 / 2 | 1 / 1 | 0 / 0 | 1 / 1 |
| HEVC | 3 / 2 | 1 / 1 | 0 / 0 | 1 / 1 |
| AV1 | 1 / 0 | 0 / 0 | 0 / 0 | 1 / 1 |

这一枚举结果反映本机公开的 MFT 注册方式。FFmpeg 下的 Quick Sync 使用另一套入口；AV1 能通过该入口实际生成码流。

## 同亮度质量的有效载荷码率

使用同一 1280×720、30 FPS、120 帧的合成滚动办公文字，先生成无损基准。每种编码器测 6 个码率配置。统计编码视频包的实际字节，逐帧软件解码后和无损基准比较亮度 PSNR。使用相邻实测点对码率取对数插值，表内单位为 Mbit/s。

| 亮度 PSNR | H.264 QSV | HEVC QSV | AV1 QSV | x264 | x265 | libaom AV1 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 24 dB | 1.108 | 1.030 | 0.592 | 1.132 | 0.888 | 0.973 |
| 28 dB | 1.684 | 1.726 | 0.982 | 1.529 | 1.252 | 1.599 |
| 32 dB | 2.243 | 2.556 | 1.404 | 1.997 | 1.558 | 2.054 |

AV1 QSV 在这份素材上达到同亮度 PSNR 时，比 H.264 QSV 少约 37%–47% 的有效载荷。HEVC QSV 在 24 dB 有小幅收益，在 28 dB 和 32 dB 需要更多有效载荷。软件编码器的结果也受预设影响，表中的 x265 与 libaom 结论限于本次设置。

硬件编码使用 NV12 系统内存输入。显式 D3D11 上传在本机 FFmpeg 初始化阶段失败。H.264 和 HEVC 强制零 B 帧；AV1 QSV 在低码率下显式设置 `-bf 0` 返回 `Invalid FrameType:0`，表中使用驱动默认值。实验计时含进程启动、解封装、编码和封装，低延迟输出顺序、端到端延迟与解码硬件覆盖仍需单独验证。

产品媒体协商保留 H.264。HEVC 和 AV1 的发布还需对应 Windows 版本、设备驱动和包内编码器的覆盖与分发授权审查。本次记录仅验证本机可执行路径和数据。

## 复现

```powershell
RelaxDesk.NativeProbe.exe --codec-capabilities
RelaxDesk.Viewer.exe --office-codec-reference build/office-codec-reference.png
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-qsv
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-software --backend software
```

每次测量输出逐点 JSONL、逐帧 PSNR 和同质量插值表。
