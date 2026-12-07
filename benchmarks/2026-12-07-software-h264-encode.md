# Host H.264 4:2:0 软件编码对照

在 Intel Core Ultra 7 265K、Windows x64 build 26300 和 .NET SDK 11.0.100 上，以 `db3fbca` 的 Release 原生 DLL 为基线。`9b37781` 为每个编码器复用相邻两行的 Cb、Cr 和色度幅度，避免反复计算重叠的五点窗口。`ef28ba9` 用 SSE2 同时执行四个像素的五点色度滤波、加权与 NV12 写入，宽度尾部继续走标量路径。两步均保留 BT.709 计算、ClearType 色边抑制与舍入顺序。

## 编码耗时

Smoke 探针以 Microsoft 软件 H.264 MFT 编码确定性的 BGRA 测试帧。每个尺寸编码 20 帧，跳过前 4 帧，输入生成和采集耗时不计入。按基线、优化、优化、基线、基线、优化顺序运行各三轮。下表为每轮 P95 的范围，单位为 ms。

| 输入尺寸 | 转换 P95 基线 | 转换 P95 优化后 | 编码 P95 基线 | 编码 P95 优化后 |
| --- | ---: | ---: | ---: | ---: |
| 642×358 | 3.08–3.19 | 0.46–0.52 | 4.22–4.29 | 1.51–1.59 |
| 1280×720 | 12.39–12.80 | 1.98–2.04 | 13.60–13.98 | 3.00–3.08 |
| 1920×1080 | 27.90–28.09 | 4.50–4.54 | 29.73–29.75 | 6.15–6.22 |
| 2560×1440 | 49.57–50.12 | 7.95–8.07 | 51.82–52.09 | 10.05–10.25 |
| 3840×2160 | 111.42–118.77 | 17.74–17.85 | 114.86–122.75 | 21.09–21.53 |

只复用色度行的中间版在预跑中将 2560×1440 的转换 P95 从 49.92 ms 降至 19.41 ms，编码 P95 从 52.00 ms 降至 21.53 ms。

基线、中间版和最终版将 233 组 NV12 输出按顺序合并，SHA-256 均为 `B40670E554FF423844880C23E347CCEE08CA8C541CD8D05B73A1896C8A984CDB`。样本包含随机像素、灰阶、近中性像素、交替色边和混合模式，覆盖两像素边界、标量尾部及五种整帧尺寸。

## 会话回归

- Release Host、Viewer 和 Smoke 构建均为零警告、零错误。
- Viewer 的 `software-encode`、`software-encode-budget`、`software-resolution-budget` 和 `hardware-encode-fallback` 四项配置回环通过。压力解除后恢复 30 FPS，持续压力下画面从 1080p 切到 720p，切换用时 15.13 秒。
- 本机物理 2560×1440 屏幕通过 `--independent-display-capture`、`--independent-display-capture-scaled`、`--independent-display-capture-runtime-fallback` 和 `--independent-display-capture-scaled-runtime-fallback`。覆盖 DXGI 硬编、GDI 缩放软编以及原尺寸和 720p 在同一固定证书 TLS 绑定上的硬编到软编回退。
- 物理双机、混合 DPI 双屏和输入到发光仍待现场验收。[双机验收步骤](../docs/PHYSICAL-ACCEPTANCE.md)

## 复测

在各版本的源代码目录运行 `scripts/build-native.ps1`，保留各自的 Release `RelaxDesk.Native.dll`。从当前源代码树构建同一个 Smoke，然后以独立进程依次加载各版本原生 DLL。

```powershell
dotnet build src/RelaxDesk.Smoke/RelaxDesk.Smoke.csproj -c Release --artifacts-path build/software-h264-probe
$probe = 'build/software-h264-probe/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.dll'
dotnet $probe --software-h264-encode-probe '<旧版 RelaxDesk.Native.dll 路径>' pixels
dotnet $probe --software-h264-encode-probe '<新版 RelaxDesk.Native.dll 路径>' pixels
dotnet $probe --software-h264-encode-probe '<旧版 RelaxDesk.Native.dll 路径>' timing
dotnet $probe --software-h264-encode-probe '<新版 RelaxDesk.Native.dll 路径>' timing
```

本轮三组像素摘要、六轮耗时和会话验证的原始日志位于 `build/mstsc-sw-encode-color`。
