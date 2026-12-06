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

硬件编码使用 NV12 系统内存输入。显式 D3D11 上传在本机 FFmpeg 初始化阶段失败。H.264 和 HEVC 强制零 B 帧。AV1 QSV 在目标 0.35 Mbit/s 时显式设置 `-bf 0` 返回 `Invalid FrameType:0`，这组同质量码率表使用驱动默认帧结构。离线实验的计时包含进程启动、解封装、编码和封装。

产品媒体协商使用 H.264。HEVC 和 AV1 的发布还需对应 Windows 版本、设备驱动和包内编码器的覆盖与分发授权审查。

## 逐帧送入常驻编码器

2026-12-07 使用同一套滚动文字素材和角色包 FFmpeg 9.1，将 120 张 1280×720 NV12 帧按 30 FPS 逐张送入同一个 FFmpeg 进程。每包通过立即刷新的 `framecrc` 分支记录到达时间，另一分支保存同一组编码包供完整解码和亮度 PSNR 比较。每次从提交输入帧开始计时，止于读到对应的编码包记录。稳态分位数跳过前 15 帧，另记关闭输入后输出的包数。此口径包含输入管道、编码、封装分支和本机调度。[FFmpeg tee 与 framecrc 文档](https://ffmpeg.org/ffmpeg-formats.html)

三个编码器均设定 `veryfast`、`async_depth=1` 和 30 帧 GOP。H.264 与 HEVC 基线使用 `-bf 0`，AV1 基线使用驱动默认帧结构。低延迟组合额外请求 `-flags:v +low_delay`、`-b_strategy 0` 和 `-low_delay_brc 1`。AV1 另以 `-bf 0` 单独测试。0.8 Mbit/s 的驱动回读中，AV1 的默认和低延迟组合均为 `GopRefDist=8`、`LowDelayBRC=OFF`，`-bf 0` 回读 `GopRefDist=1`。[FFmpeg QSV 选项](https://ffmpeg.org/ffmpeg-codecs.html) · [Intel oneVPL GOP 定义](https://intel.github.io/libvpl/latest/API_ref/VPL_structs_cross_component.html)

每种配置和码率各重复三轮，稳态输入速率为 29.70–29.77 FPS。表内的码率为实际视频包有效载荷，保留初始关键帧。

| QSV 配置 | 目标 0.8 Mbit/s P95 | 实际 Mbit/s / PSNR dB | 目标 1.2 Mbit/s P95 | 实际 Mbit/s / PSNR dB | 输入结束后输出的包 |
| --- | ---: | ---: | ---: | ---: | ---: |
| H.264，`-bf 0` | 2.71–2.80 ms | 0.922 / 22.73 | 2.72–2.87 ms | 1.362 / 25.43 | 0 |
| HEVC，`-bf 0` | 2.80–2.88 ms | 0.873 / 22.82 | 2.77–2.89 ms | 1.272 / 25.51 | 0 |
| AV1，默认 | 242.69–242.82 ms | 0.894 / 27.01 | 242.51–242.88 ms | 1.328 / 31.17 | 7 |
| AV1，低延迟组合 | 239.85–240.30 ms | 0.934 / 27.17 | 239.63–240.12 ms | 1.389 / 30.97 | 7 |
| AV1，`-bf 0` | 2.93–3.01 ms | 0.966 / 24.11 | 3.01–3.20 ms | 1.474 / 27.28 | 0 |

两档的 42 轮均按输入顺序输出 120 个包，PTS 等于 DTS，保存的样片都完整解码。AV1 改用 `-bf 0` 后消除了约七帧的等待，两个码率点的亮度 PSNR 分别降低 2.90 和 3.89 dB，实际有效载荷分别增长约 8% 和 11%。绝对画质和码率也随帧结构改变，前表使用 AV1 默认帧结构的同质量码率收益需用低延迟设置重新评估。H.264 和 HEVC 加低延迟组合的码率和 PSNR 与各自基线相同，P95 仍处于 2.69–2.92 ms。各配置首包包含初始化，AV1 默认取样为 549–559 ms，`-bf 0` 为 418–431 ms。逐包与编码日志在 `build/mstsc-office-codecs-paced-{800000,1200000}`。

0.35 Mbit/s 下，FFV1 文件输入和逐帧 NV12 输入的 AV1 `-bf 0` 都复现 `Invalid FrameType:0`，编码器没有输出包。FFV1 文件输入在 0.8 Mbit/s 下完成 120 帧。补测的逐帧 NV12 单轮在 0.55 Mbit/s 下完整解码 120 帧，P95 为 3.05 ms，实际有效载荷 0.682 Mbit/s，亮度 PSNR 为 22.08 dB。逐帧 NV12 边界日志位于 `build/mstsc-office-codecs-paced-final-{350000,550000}`。

### 硬件解码

本机对 0.8 Mbit/s 的 H.264、HEVC、AV1 默认和 AV1 `-bf 0` 样片运行 FFmpeg D3D11VA 解码。四组均产生 120 张 D3D11 帧，读回后每帧 NV12 CRC 与同一文件的软件解码一致。该验证覆盖本机 D3D11VA 解码和读回，Viewer 的解码队列、GPU 提交、实际桌面和其他设备仍有独立的验收项。原始结果位于 `build/mstsc-office-codecs-decode-validation/pixels.json`。

## 复现

```powershell
RelaxDesk.NativeProbe.exe --codec-capabilities
RelaxDesk.Viewer.exe --office-codec-reference build/office-codec-reference.png
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-qsv
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-software --backend software
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-paced-800k --paced --rate 800000
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-paced-1200k --paced --rate 1200000
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-paced-350k --paced --rate 350000 --samples 1
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-paced-550k --paced --rate 550000 --samples 1
ffmpeg -xerror -hwaccel d3d11va -hwaccel_output_format d3d11 -i build/office-codec-paced-800k/av1_qsv-zero-b-1.mkv -vf "hwdownload,format=nv12" -f framecrc -
```

离线模式输出逐点 JSONL、逐帧 PSNR 和同质量插值表。逐帧模式默认每项执行三轮，输出 `paced-measurements.jsonl`、逐包时序、编码器日志、逐帧 PSNR 和本次编码的样片。
