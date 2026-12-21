# 视频分片重放

基准 `bdf2d39ebd2cc09981beb7273e893177f0f60b62`，Windows x64、.NET SDK 11.0.100。运行以下命令生成逐轮 JSONL 与一秒的逐片明细。结果文件放在忽略目录，提交号由同一工作树的 git 命令记录。

```powershell
New-Item -ItemType Directory -Force artifacts/video-replay
git rev-parse HEAD > artifacts/video-replay/sha.txt
dotnet build src/RelaxDesk.Tests -c Release
dotnet run --no-build --project src/RelaxDesk.Tests -c Release -- --video-impairment-replay > artifacts/video-replay/replay.jsonl
dotnet run --no-build --project src/RelaxDesk.Tests -c Release -- --video-impairment-replay --trace late-5 > artifacts/video-replay/detail.jsonl
```

## PR 1 基线与口径

- 调用实际 DatagramVideoChannel 的 Write 和 Read，使用本地虚拟微秒时钟。每秒 30 个带序号的合成媒体包，1280×720 H.264 头，载荷 4800 字节，每半秒固定独立帧 20000 字节，1200 字节分片上限。逐帧检查所有字段、载荷、元数据和单调序号。没有真实压缩或解码。恒定独立帧计划使损伤前后发送字节可比，恢复请求仅通过 KeyFrameRecovery 计数，不驱动编码器。不能从中推断真机恢复时长或画质。
- 每轮从启动起计 90 秒，种子 71/72/73，正向串行化速率 5 和 20 Mbps，无反向流量、底层拥塞控制或反馈。random05/1/3 分别独立丢 0.5/1/3%，burst 每包以 1/350 概率启动连续 2–5 包丢失，outage 每秒 [100,350) ms 中断，late-N 每三秒让第二帧尾片比后继完整晚 N ms，mixed 为 1% 加晚 4 ms。明细的 Sent 和 Arrival 为相对微秒，null 表示丢失。重复包不重复计费。
- Admitted 是 VideoContinuity 接受的不同源帧数。Fps 和 Missing 使用此口径。间隔含首尾，整轮最近秩，FreezePercent 为各间隔超过 100 ms 的多余部分之和除以轨迹时长再乘百。RecoveryMs 从连续性首次拒绝到下一次接受，Unrecovered 标记结束时尚未恢复的拒绝事件。末帧丢失且没有后继时看 Missing 和尾间隔。Bytes 是单向应用数据报总字节，含分片头、媒体头、元数据、KeyPayload、PredictedPayload 和 ParityBytes。峰值为对齐的 100 ms 和 1 秒窗口字节。未测线速。
- 在基准代码加入测试夹具后保存 before.jsonl，再加入诊断保存 pr1.jsonl。72 轮的字节、交付、断档、恢复与间隔逐项相同。夹具的 PeakDepth 从仅交付后读取改为每次收包前也读取，干净轨迹从漏报 0 更正为 1。5 Mbps 种子 71 每轮 16,860,600 字节，干净时 2700 帧、冻结 0%，晚 2/5/10/25/80 ms 均为 2280 帧、30 次断档、冻结 13.33%，随机 1% 为 2035 帧、82 次断档、冻结 20.48%。这是固定 GOP 下的连续性代理值。
- 开启详细诊断后按本地连接关联号和 path 分段，每路径最多记录前 12 次淘汰、每次至多 4 个缺片索引。仅在缺片全部被后续等长数据报覆盖时记录 quic_video_late_coverage。缺少该记录仍为未知，尤其是缺首片、校验片、超过上限或日志截断时。不能据此认定可解码。retired_ticks 只在同进程内有意义。接收溢出沿用 QuicPathStatistics.ReceiverQueueDrops，发送队列丢弃沿用 HostSend.VideoQueueDrops，另记过期跳帧和触发回退的发送失败。PipelineMetrics 新增窗口 P99，最多 4096 样本，不能把各窗口分位数平均。
- 仍需专用双机、Android 和网关注入，按 LAN、ICE、直连、Relay 与实际承载分段，验证呈现、输入响应、文字误差、网络总量、资源及 30 分钟稳定性。此处未采集屏幕或输入，未在生产环境注入损伤。回退时按提交逆序 git revert。

## PR 2 预测帧乱序实验

基准 5a4c8771。Windows Viewer 启动前可设置 `$env:RELAXDESK_VIDEO_REORDER_MS='5'`，只接受 2、5、10，删除变量并重启即关闭。仅当前已呈现代次、标准编码连续、未暂停或恢复、前帧已知且仅缺一片、后继为同流预测帧时考虑等待。上限同时受半帧周期、距上次呈现 100 ms 的余额和组帧剩余寿命限制。此为本地时间代理，无法获知物理显示期限。保留一个后继在原有四个槽内，收到更新帧或超时即放行，硬解入口仍负责判断可解码性。没有协议或发送改动。Android 保持原行为，自动测试确认三种编码断档后队列拒绝预测帧，直到独立帧重建。

```powershell
foreach ($w in 0,2,5,10) {
    dotnet run --no-build --project src/RelaxDesk.Tests -c Release -- --video-impairment-replay --window $w > "artifacts/video-replay/w$w.jsonl"
}
```

每个窗口 72 轮，每轮均 16,860,600 应用字节。5 Mbps、种子 71，干净轨迹四档均 2700 帧，间隔 P99 58.07 ms，零等待。严格在期限前才挽救，恰好到期按超时处理。

| 轨迹 | 窗口 ms | 挽救 / 等待 | 接受帧数 | 断档 | 冻结占比 |
|---|---:|---:|---:|---:|---:|
| mixed | 0 | 0 / 0 | 1721 | 97 | 30.59% |
| mixed | 2 | 0 / 86 | 1721 | 97 | 30.59% |
| mixed | 5 | 28 / 95 | 2035 | 82 | 20.44% |
| mixed | 10 | 28 / 95 | 2035 | 82 | 20.44% |
| late-5 | 0 | 0 / 0 | 2280 | 30 | 13.33% |
| late-5 | 10 | 30 / 30 | 2700 | 0 | 0% |

mixed 最差轮次为 5 Mbps 种子 72，0→5 ms 从 36.48% 降至 26.08%。纯随机丢失、突发和中断没有挽救收益，未补齐的缺口额外推迟断档通知最多一个窗口。虚拟时间无法验证真实定时器调度、GPU 呈现或现网乱序分布。保持默认关闭。

## PR 3 窄带快速保护

基准 e4ab855b。运行 `dotnet run --project src/RelaxDesk.Tests -c Release -- --automatic-quality-network-model` 与 `dotnet run --project src/RelaxDesk.Android.Tests -c Release`。用相同输入调用实际 ObserveNarrowLink，结果见 pr3-before.log、pr3-after.log。此快速入口目前由 Android 自动画质使用。

每秒 3 帧、30000 字节、RTT 180 ms、空队列的低活动样本，原先第 2 秒建议从 30 FPS、4 Mbps、1080p 上限降至 5 FPS、156 kbps、720p。单次 310 ms 尖峰也相同。换路径到稳定 300 ms 时第 4 秒出现同样降档。修改后这三组 6 秒内均不降档。持续背压、队列丢帧、持续升至 250 ms 仍在第 2 秒给出相同保护建议，新增连续非空队列用例也在第 2 秒触发。常规窗口、Host 限速和授权不变。

只对以绝对 RTT 和低帧率为依据的快速分支增加连续排队证据。缺少队列遥测且 RTT 平稳时可能较晚发现真实容量下降。未测真机可读性恢复或总体字节，未改变 Host 采集节奏、跨层控制或 Relay 策略。

## PR 4 同额字节下的预测帧 XOR 离线试验

基准 f3ddbb1d。运行 `dotnet run --project src/RelaxDesk.Tests -c Release -- --video-protection-replay > artifacts/video-replay/protection.jsonl`。90 秒，5/20 Mbps，三个种子，干净与独立丢包 0.5%、1%、3%，各跑 0/3/6% 预算，共 72 轮。保持关键帧交错保护。为避免片数变化干扰，三档预测帧都固定 5 片，基线载荷改为 5600 字节。每秒两组独立帧后的前 0、3+2、5+5 个预测帧各增加一片等长校验，从当秒 28 帧预测载荷中均摊扣回，实际占总额 0%、2.86%、5.72%。原数据报使用相同丢失位置，额外校验用独立随机种子。按实际分片字节异或，只有校验抵达且恰缺一片时还原并送回真实 Read 校验。未改变线上格式。

5 Mbps 种子 71，1% 随机丢包，每轮 18,876,600 字节。

| 预算 | 预测载荷字节 | 修复并通过连续性 | 接受帧数 | 请求 | 冻结占比 | 100 ms 峰值字节 |
|---|---:|---:|---:|---:|---:|---:|
| 0% | 14,112,000 | 0 | 2035 | 150 | 20.36% | 35582 |
| 3% | 13,572,000 | 15 | 2160 | 124 | 16.16% | 37554 |
| 6% | 13,032,000 | 42 | 2387 | 83 | 8.55% | 37124 |

同组最差种子 72 为 25.99% / 18.06% / 12.23%。6% 预算下少了 1,080,000 字节预测载荷，且短时峰值上升。合成数据不能证明同画质，未模拟反馈驱动的独立帧节省、拥塞、突发对校验的相关损失或补发。保持离线，任何上线都须另行协商能力，禁止复用旧能力语义。

## PR 5 静态精修字节与文字质量

基准 e9548eb1。使用现有 Release 原生库（本机 SHA-256 为 C24FB48BD97FE3E7E72073C8BB9B487EF026807703C1E9DF07228DBCE788997F），运行以下命令。脚本默认各跑三轮，生成 settle/comparison.csv 与逐轮 JSONL。AV1 需要支持的设备，另跑 `./scripts/benchmark-static-refinement.ps1 -Modes av1`，本机返回 0x8000FFFF，没有兼容的 D3D11 AV1 编码器。

```powershell
dotnet build src/RelaxDesk.Host -c Release
dotnet build src/RelaxDesk.Viewer -c Release
./scripts/benchmark-static-refinement.ps1
dotnet run --project src/RelaxDesk.Tests -c Release -- --pipeline-metrics
```

复用 OfficeTextQuality 的 1280×720 文字和误差计算。每轮 30 FPS 时间戳，前 24 帧每帧滚动 6 行像素，随后重复最后画面 6 次，比较同一码流的 0/1/2/6 次精修前缀。输出的 100/300/500/1000 ms 采样按源帧周期取当时最后已输出画面，无新帧则保留旧图。耗时为完整 30 次提交的本机 API 最近秩 P95，包含解码回读。没有真实网络、显示时钟或后续动态 GOP。以下字节为整段编码载荷。

| 8 Mbps 编码路径 | 默认 6 帧 → 候选 | 载荷字节 | 节省 | 亮度 MAE | 彩色语法误差 |
|---|---|---|---:|---|---|
| Intel Quick Sync H.264 | 6 → 2 | 714841 → 601513 | 15.85% | 0.319 → 0.321 | 8.862 → 8.864 |
| Intel Hardware H265 | 6 → 2 | 694696 → 581352 | 16.32% | 0.278 → 0.286 | 8.979 → 8.977 |
| Microsoft software H264 | 6 → 6 | 475905 → 475905 | 0% | 0.718 → 0.718 | 9.580 → 9.580 |

三轮的上述载荷与误差一致，2/5 Mbps 均保留 6 帧。2 Mbps 硬件 H.264 的第 2 次到第 6 次精修将 MAE 从 1.875 降至 1.420，过早停止会明显退化。脚本标出任一采样亮度或彩色误差升幅超过 5% 的结果供复核。

Host 启动前可设置 `$env:RELAXDESK_STATIC_REFINEMENT_BUDGET='1'`。默认关闭，删除环境变量并重启可回退。只为 DXGI、非 Hybrid、硬件 H.264/HEVC 的连续缓存预测输出试验。目标每帧每像素至少 0.25 bit，前两次已用至少半个标称帧的字节时，取消后四次缓存采集。切换、强制刷新与真实动态帧继续走原路径。阈值仅有单机素材支持。未验证实际 DXGI Host → Viewer 端到端节省、其他驱动与内容、运动重启后的码控或 Hybrid 连带开销。

## 回归入口

```powershell
dotnet run --project src/RelaxDesk.Tests -c Release -- --core
dotnet run --project src/RelaxDesk.Tests -c Release -- --weak-network-recovery
dotnet run --project src/RelaxDesk.Tests -c Release -- --datagram-slice-loss
dotnet run --project src/RelaxDesk.Tests -c Release -- --datagram-loss-model
dotnet run --project src/RelaxDesk.Android.Tests -c Release
```

本轮 Core 通过 31456 项（不含完整 TLS 套件），弱网恢复 286 项，阶段指标 39 项，自动画质模型 179 项。Android 托管测试通过。Windows Viewer、Host 与 Tests Release 构建通过。以上没有替代配对、跨机互通、网关整形和物理验收。
