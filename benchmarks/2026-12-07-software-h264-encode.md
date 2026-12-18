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
- 物理双机、混合 DPI 双屏和输入到发光仍待现场验收。[双机验收步骤](../docs/acceptance/PHYSICAL-ACCEPTANCE.md)

## 1440p 实屏办公滚动

沿用同一台 2560×1440 HDR Windows 主机和同一个 Viewer。生产 Host 与 Viewer 通过固定证书 TCP/TLS 回环，采集全屏办公文字滚动靶面。三组使用同一个 Host 托管构建，分别加载旧版软编原生 DLL、优化后的软编原生 DLL，以及同一优化 DLL 的硬编路径。三种配置交替执行，每组计三次。每次预热五个不同标记，测量接下来的 60 个标记，全部使用硬件解码和 WPF 位图提交。

| 编码路径 | Host 编码 P95 (ms) | 绘制请求到提交 P95 (ms) | WPF 提交 FPS | Host 进程 CPU |
| --- | ---: | ---: | ---: | ---: |
| 基线软件 H.264 | 48.56–48.91 | 208.58–215.62 | 15.84–15.89 | 5.03–6.15% |
| 优化后软件 H.264 | 11.08–11.55 | 130.66–132.98 | 18.00–18.35 | 1.87–3.60% |
| 硬件 H.264 | 5.23–5.56 | 123.95–131.49 | 18.36–18.46 | 0.80–1.37% |

新版软件编码的绘制到 WPF 提交 P95 中间值缩短 77.28 ms。Host 进程 CPU 按逻辑处理器总数归一化，包含媒体会话预热。GPU 使用率未采集。各轮 Host 采集 P95 分别为 0.74–0.83、28.89–29.08 和 28.91–29.01 ms，表示采集调用内的耗时。绘制请求到提交止于本机 WPF 位图提交，物理出光与双机链路另需现场采样。

使用最终构建复测普通 4:2:0、4:4:4 和 RGB 刷新恢复，三项均通过。`--bitmap-probe-contracts <Host.dll> h264-hardware-policy` 验证 Host 强制软编时硬编探针报错退出。两个 `--remote-bitmap-probe` 编码模式也在本机通过保存的临时登录、证书固定、单次审批和独立办公靶面的回环，每种均确认 60 个标记和对应的实际编码路径。原始日志位于 `build/mstsc-motion-encoder-compare`。[实屏与远程运行方法](../docs/benchmarks/BENCHMARK-COLLECTION.md#remote-bitmap-collection)

## 解包产物复测

使用同版本自包含角色包 `0.4.2-roles.20261207-081609.g1819c77`，运行 `-VerifyPhysicalEncoderPaths`。两种模式各呈现 60 个 2560×1440 HDR 实屏标记。软编的 Host 编码 P95 为 11.49 ms，绘制请求到 WPF 提交 P95 为 134.54 ms。硬编两项为 5.48 和 124.12 ms。强制软编的策略反例在第一帧明确拒绝硬编采样。完整验收通过 153 项断言，报告位于 `build/mstsc-encoder-path-package-verification-final/result.json`。

另用同一对解包程序交替运行软编、硬编各三轮。`scripts/measure-resources.ps1` 核对 PID 和创建时间，对两端每轮各取三次 GPU 引擎样本。表中是各轮峰值的范围，使用驱动上报的计数器名称。

| 编码路径 | Host `3D` | Host `VideoDecode` | Viewer `3D` | Viewer `VideoDecode` |
| --- | ---: | ---: | ---: | ---: |
| 软件 H.264 | 3% | 0% | 5–6% | 2% |
| 硬件 H.264 | 3% | 5–6% | 5% | 2% |

本轮采样未返回单列的 `VideoEncode` 计数，两条路径由帧头编码标志校验，Viewer 各轮均硬解 60 帧。原始进程及 GPU 样本位于 `build/mstsc-encoder-path-package-tools/resources`。双机 GPU、物理出光及 MSTSC 对照仍需现场采样。

同一包的 `--codec-paced-1440p` 另以 8 Mbit/s 目标编码合成画面，每档采样五秒。软编在 30 和 60 FPS 两档分别输出 150 和 300 帧，编码 P95 为 10.02 和 10.04 ms，单次调用超出帧预算的次数均为 0。硬编的两档编码 P95 为 6.21 和 5.95 ms。实屏回环的 WPF 提交约为 18 FPS。定时探针仅覆盖从 BGRA 输入到 H.264 输出的编码阶段。

## 1440p HDR 靶面与采集节奏

保持同一个 `g1819c77` Host 和硬编、硬解路径，将办公靶面改用高精度等待。旧、新靶面各交替三轮，每轮提交 60 个不同标记。绘制请求速率从 23.30–23.83 增至 28.84–29.50 FPS，WPF 提交速率分别为 17.78–18.23 和 18.24–18.46 FPS。此轮更改的是测试负载的时序，原始日志位于 `build/mstsc-office-motion-clock`。

将靶面放在独立进程，直接以 `--desktop-capture-cadence` 读取同一 2560×1440 HDR 屏幕。两轮各有 5 帧预热和 90 个测量帧。Windows Graphics Capture 的源时间戳间隔 P50/P95 为 41.67/62.50 ms，采集返回间隔 P50 为 42.16–42.25 ms。探针的计时止于采集调用返回。

另试验把 Host 节奏计时提前到开始采集时。固定新版靶面后，硬编的提交间隔 P95 由 62.86–63.35 变为 62.84–63.73 ms，采集调用 P50 从 27.69–27.78 增至 56.50–57.02 ms。软编、4:4:4 和 RGB 的提交速率同样接近。独立靶面的硬编 TLS 回环两组各两轮，基线为 21.99–22.78 FPS，试验版为 21.82–22.29 FPS。该轮试验已撤回。采集与回环日志位于 `build/mstsc-capture-frame-budget`。[直接采集方法](../docs/benchmarks/BENCHMARK-COLLECTION.md#native-desktop-capture-cadence)

### 连续靶面的 WPF 合成对照

固定高精度绘制请求、同一个 `g1819c77` Host 和 2560×1440 HDR 实屏，将连续滚动靶面从强制软件合成改为 WPF 默认合成。独立靶面两组各直接采集两轮，预热后各有 90 个样本。WGC 源帧间隔 P95 从 62.50 ms 降至 41.67 ms，间隔均值由 46.53–46.76 ms 降至 33.56 ms。使用独立靶面的硬编 TLS 回环各两轮，提交从 21.04–22.61 升至 28.94–29.40 FPS。

同进程靶面回环则每种模式交替测两对，每轮提交 60 个不同画面标记。下表 P95 从绘制请求计到 WPF 位图提交。

| 媒体路径 | 强制软件合成 FPS | 默认合成 FPS | 旧 P95 (ms) | 新 P95 (ms) |
| --- | ---: | ---: | ---: | ---: |
| 4:2:0 硬编 | 18.41–18.46 | 26.81–27.81 | 116.85–117.06 | 67.06–69.57 |
| 4:2:0 软编 | 18.00–18.12 | 28.84–28.88 | 122.07–124.21 | 74.16–77.31 |
| 4:4:4 | 18.01–18.51 | 27.76–28.58 | 135.86–136.91 | 84.91–86.80 |
| RGB 差分刷新恢复 | 18.48–18.49 | 27.57–27.74 | 126.74–128.97 | 73.79–80.70 |

默认合成的八轮各获得 60 个有序的 `paint_request_to_source` 和 `source_to_receive` 样本。两轮 RGB 恢复均跳过序号 11，经一次刷新从独立帧 13 继续提交。逐帧控制的 4:2:0 与 4:4:4 单窗口检查各通过 30 帧并释放全部原生资源。记录位于 `build/mstsc-wpf-composition-final` 及 `build/mstsc-capture-frame-budget/composition-*.json`。本轮衡量了靶面合成方式对实屏基准的影响。[复测方法](../docs/benchmarks/BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs)

## 30 与 60 FPS 的实屏档位对照

`--fps 30` 和 `--fps 60` 同时设置绘制目标和会话请求。60 FPS 的逐帧滚动步长减半，两个档位的名义滚动速度相同。固定同一 2560×1440 HDR 屏幕与基线 `g1819c77` Host，每种媒体路径各交替两轮，每轮提交 60 个测量标记。Host 同意每个请求。本次协商的 4:2:0 码率目标为 8 Mbit/s。

| 媒体路径 | 30 档提交 FPS | 60 档提交 FPS | 30 档绘制到提交 P95 (ms) | 60 档绘制到提交 P95 (ms) |
| --- | ---: | ---: | ---: | ---: |
| 4:2:0 硬编 | 28.16–29.36 | 46.03–47.73 | 64.09–64.39 | 48.79–53.29 |
| 4:2:0 软编 | 27.91–28.84 | 43.68–46.43 | 70.87–72.65 | 56.17–57.51 |
| 4:4:4 | 28.00–28.23 | 44.96–45.61 | 85.70–87.77 | 73.59–74.66 |
| RGB 差分 | 28.18–29.03 | 43.04–43.85 | 86.51–86.58 | 74.82–89.66 |

60 FPS 档的靶面实际请求约 57–58 FPS。独立靶面的两轮直接采集各测 90 帧，WGC 采集返回间隔的均值为 20.82–20.83 ms，约每秒 48 次。另一次独立靶面回环使用调整后的 Host，硬编和 4:4:4 各完成 60 帧，提交分别为 50.90 和 49.12 FPS。测试窗口涵盖同机 HDR 办公滚动。

RGB 刷新恢复仍从被跳过的序号 11 经一次请求回到独立帧 13。4:4:4 的 100 Mbit/s 下行限速回环仍提交 60 帧，速率为 15.27 FPS。部分源时间戳与 Host 实测编码耗时相矛盾，探针排除对应的分段样本并保留完整的绘制至提交样本。原始记录位于 `build/mstsc-office-motion-60`、`build/mstsc-office-motion-60-final`、`build/mstsc-capture-budget-shipping` 和 `build/mstsc-capture-frame-budget/cadence-*.json`。

### Host 帧预算包含采集等待

用默认合成靶面复测之前的 Host 试验。每个成功采集的帧从开始取帧时计入帧间预算。30 档每种媒体路径各交替五对，每轮提交 60 帧。下表给出各轮提交 FPS 和绘制到提交 P95 的中间值。

| 媒体路径 | 基线 FPS | 调整后 FPS | 基线 P95 (ms) | 调整后 P95 (ms) |
| --- | ---: | ---: | ---: | ---: |
| 4:2:0 硬编 | 27.61 | 28.26 | 63.07 | 57.64 |
| 4:2:0 软编 | 28.58 | 29.62 | 71.10 | 60.93 |
| 4:4:4 | 27.93 | 29.43 | 83.46 | 80.50 |
| RGB 差分刷新恢复 | 27.23 | 28.76 | 81.51 | 74.94 |

60 档各两对提交速率的范围重叠。调整后的 Host 通过 308 项媒体设置和自动画质检查，另通过软件限帧与降分辨率、4:4:4 发送背压、静止刷新和硬编故障回退。详细日志位于 `build/mstsc-office-motion-60-final` 与 `build/mstsc-capture-budget-shipping`。

## WGC 高帧率采集间隔

在同一台 2560×1440、144 Hz 的 HDR Windows 实机上，独立滚动靶面请求 60 FPS。直接采集每轮预热五帧，再测 90 个不同的源帧。WGC 默认最小更新间隔读回为 16 ms，四轮的平均源帧间隔均约 20.83 ms（48.00 FPS）。将会话间隔设为 8.33 ms 时，两轮平均源帧间隔均为 16.98 ms（58.91 FPS），源帧间隔 P95 为 27.78 ms。

Host 在 WGC 接口可用且协商帧率达到 60 FPS 时，将最小更新间隔缩短到至多半个目标帧周期。更低档位使用该会话的系统默认值。同一个采集实例在 30 → 60 → 30 → 60 切换时读回 16 → 8.33 → 16 → 8.33 ms，每档验证了 20 个不同的帧，并在释放后确认原生图形资源计数为零。旧版 Windows 上缺少该接口时继续使用其默认采集行为，本轮使用的机器提供了该接口。[Windows Graphics Capture 最小更新间隔](https://learn.microsoft.com/uwp/api/windows.graphics.capture.graphicscapturesession.minupdateinterval)

固定同一 Viewer 和实屏，基线 Host 为 `1e694c4`。每种模式在本机固定证书 TLS 回环各交替测两对，每轮采样 60 个不同的 WPF 提交标记，协商上限为 60 FPS。

| 媒体路径 | 基线提交 FPS | 调整后提交 FPS | 基线绘制到提交 P95 (ms) | 调整后绘制到提交 P95 (ms) |
| --- | ---: | ---: | ---: | ---: |
| 4:2:0 硬编 | 44.68–48.27 | 55.82–59.13 | 46.51–83.70 | 51.67–55.84 |
| 4:2:0 软编 | 44.17–44.31 | 54.28–55.27 | 57.12–58.81 | 55.11–76.74 |
| 4:4:4 | 45.03–45.45 | 48.35–48.84 | 79.67–91.20 | 81.09–82.85 |
| RGB 差分刷新恢复 | 40.24–41.18 | 49.46–49.92 | 80.24–85.14 | 83.33–87.47 |

四条路径的短窗口提交速率提升，绘制到提交的尾延迟仍随轮次波动。Host 采集耗时 P50 在硬编对照中从 15.18–15.46 降到 1.88–8.06 ms，在 4:4:4 中从 2.47–2.48 降到 0.66–0.69 ms。双机持续帧率和输入到发光延迟仍待现场测量。原始 A/B 日志位于 `build/mstsc-wgc-interval-test` 和 `build/mstsc-wgc-rate-shipping`。[双机采样方法](../docs/acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)

Windows x64 自包含角色包 `0.4.2-roles.20261207-091528.g6b2cc96` 通过两份 ZIP 的 SHA-256、解包清单的 1,499 个文件和 Host、Host UI、Viewer 的原生 ABI 5 DLL 一致性检查。解包后运行六轮同机实屏验证，覆盖 60 FPS 档的四种媒体模式、硬编 30 FPS 档和 100 Mbit/s 视频限速下的 4:4:4。六轮各提交 60 个不同标记，30 和 60 档分别读回 16 和 8.33 ms。RGB 跳过序号 11 后发送一次刷新请求，自独立帧 13 恢复。限速 4:4:4 的提交速率为 15.21 FPS。打包产物位于 `build/mstsc-wgc-rate-roles`，报告位于 `build/mstsc-wgc-rate-role-verification/result.json`。

### 30 秒稳态复测

固定同一 1440p HDR 靶面和 Viewer，用源码归档构建优化前的 `1cc395a` Host，对比已解包的 `6b2cc96` Host。两端协商 60 FPS 和固定证书 TLS。`--steady-state` 先预热至少 3 秒和 5 个有效标记，再测约 30 秒。表中只汇总完整测量窗口。

| 媒体路径 | 完整窗口数（基线 / 新版） | 提交 FPS（基线 / 新版） | 绘制到提交 P95 ms（基线 / 新版） |
| --- | ---: | ---: | ---: |
| 4:2:0 硬编 | 2 / 2 | 47.60 / 55.70–56.12 | 46.58–46.76 / 48.25–48.90 |
| 4:4:4 | 1 / 2 | 45.33 / 50.38–50.78 | 70.15 / 77.07–78.06 |

硬编新版每轮提交 1,671–1,684 帧，提交间隔 P95 从 22.54–22.58 升至 28.18–28.25 ms。4:4:4 新版每轮提交 1,512–1,524 帧，Viewer 解码 P95 为 17.21–17.40 ms，基线为 17.21 ms。4:4:4 的基线只获得一个完整窗口，尾延迟的差值仍需补录配对样本。

旧 Host 的第二个 4:4:4 样本在约 11 秒后没有继续提交新标记。随后旧版软编与新版 4:4:4 的独立靶面回环也未取得可用标记，控制 TLS 仍有流量。4:4:4 的同机重试发出了 2,600 多次绘制请求，Viewer 收到 3–4 帧且均不含有效靶面标记。新版硬编诊断轮的靶面完成 2,638 次绘制请求和 2,638 次 WPF `OnRender` 调用，Host 在 45 秒内发送 23 帧，Viewer 收到 22 帧，均没有有效标记。桌面合成至采集之间的具体停顿位置仍待确认。原始成功和失败记录均位于 `build/mstsc-steady-motion`。软编、RGB、限速的完整稳态对照以及双机持续帧率仍待采样。[稳态复测方法](../docs/benchmarks/BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs)

后续隔离复测确认，显示器处于关闭状态时可在没有编解码、TLS 或 Viewer 提交的情况下复现。独立靶面启动后，原生 WGC 探针在 12 秒内只取得 2 个前进的帧时间戳，432 次等帧超时。软件 WPF 和 WinForms 对照窗口各自的 `PrintWindow` 连续读到 8 个不同的双行标记，同期整屏 GDI 读到 0 个有效标记。两种窗口均在靶面坐标处可见，窗口位置和实际分辨率匹配。Windows 的 Session 和 Console 显示通知均报告 `off`。测试中发出的临时唤醒使状态短暂切为 `on`，随后又回到 `off`，该窗口内仍未取得有效整屏标记。隔离日志位于 `build/mstsc-capture-isolation`。[Windows 显示状态通知](https://learn.microsoft.com/windows/win32/power/power-setting-guids) · [PrintWindow 行为](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-printwindow)

1640×640 合成源的 4:4:4 TLS 契约通过默认 60 帧短测，以及 `--bitmap-probe-contracts <Host.exe> h264-444 --steady-state` 的 30.030 秒采样。稳态轮在 3.016 秒预热后提交 893 帧，Host 和 Viewer 均清理了原生资源。记录位于 `build/mstsc-capture-isolation/contract-444-*.stdout.txt`，覆盖采样窗口、解码和提交。

### 解包角色的 60 FPS 合成稳态

使用 `0.4.2-roles.20261207-105730.g0d8e121` 的解包 Host 和 Viewer，通过本机固定证书 TCP/TLS 和逐轮审批运行五种模式，再反序复测。Host 的 `test-window-resolution` 生成 2560×1440 色块背景和移动矩形。Viewer 以 `--remote-bitmap-probe <IP> <端口> <用户名> <模式> --steady-state --fps 60` 采样位图提交，每轮验证协商帧率、实际编码和尺寸，预热至少 3 秒后采样至少 30 秒。实际办公滚动、物理刷新率、双机网络及输入到发光仍待现场测量。

| 模式 | WPF 提交 FPS | Host 编码 P95（ms） | Viewer 解码 P95（ms） | 提交间隔 P95（ms） | 应用层视频（Mbit/s） |
| --- | ---: | ---: | ---: | ---: | ---: |
| 4:2:0 硬编 | 58.84–58.97 | 5.84–5.87 | 5.96–5.98 | 18.92–18.96 | 7.91–7.93 |
| 4:2:0 软编 | 58.90–58.92 | 9.91–10.01 | 6.42–6.51 | 18.67–18.68 | 0.52 |
| 4:4:4 | 58.83–58.84 | 6.92–6.96 | 9.47–9.60 | 18.46–18.55 | 6.70 |
| RGB 整帧 | 58.98–59.01 | 4.27–4.29 | 1.27–1.29 | 18.75–18.78 | 121.86–121.92 |
| RGB 差分 | 59.01–59.03 | 3.75–3.84 | 2.50–2.56 | 18.92–18.94 | 5.10–5.14 |

十轮各提交 1,766–1,771 帧，窗口为 30.002–30.018 秒。4:4:4 两轮均协商六线程。RGB 差分轮分别包含 58 和 57 个独立分块帧，以及 1,713 和 1,714 个差分帧，应用层视频量约减少 96%。两种 4:2:0 路径均请求 8 Mbit/s，实际输出码率差异较大，因此画质对照仍需单独控制实际码率和内容。

原始日志和验证后的 `validated-summary.json` 分别保存在 `build/mstsc-packaged-steady-60` 下的 `packaged-runs` 和 `packaged-runs-reversed`。首轮汇总脚本的转义错误导致汇总退出非零，五个 Viewer 进程均以 0 退出，原始日志和资源清理标记已逐项重新校验。修正后的反序轮也通过 Host 清理检查。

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
