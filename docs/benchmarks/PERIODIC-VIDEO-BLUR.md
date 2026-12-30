# 周期性模糊实验复测

[实验设计与验收门槛](../design/PERIODIC-VIDEO-BLUR.md)仍然有效。实验默认关闭，不改保存的画质偏好、默认日志级别、媒体协议或弱网恢复策略。

[RelaxNetLab 与三星平板实测](PERIODIC-VIDEO-BLUR-NETLAB.md)给出实际帧周期、解码画质和静止残留对照。

## 先核对本机编码器

在 Windows 仓库根目录用 PowerShell 7 运行。使用同一次构建的 Host 与原生 DLL。

```powershell
./scripts/build-native.ps1
dotnet build src/RelaxDesk.Host -c Release
dotnet build src/RelaxDesk.Viewer -c Release
dotnet build src/RelaxDesk.Tests -c Release
$tests = 'src/RelaxDesk.Tests/bin/Release/net11.0/RelaxDesk.Tests.dll'
$app = 'src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll'
foreach ($case in '--pipeline-metrics','--weak-network-recovery','--datagram-repair','--quic-streams','--core') {
    dotnet $tests $case
    if ($LASTEXITCODE) { throw $case }
}
Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion
foreach ($mode in 'software','hardware') {
    foreach ($probe in 'codec','static') {
        dotnet $app "--$probe-blur-contracts" $mode | Tee-Object "build/blur-$probe-$mode.log"
        if ($LASTEXITCODE) { throw "$probe $mode" }
    }
}
```

- `--codec-blur-contracts` 用 1080p 合成 BGRA、60 FPS 时间戳、H.264 CBR 连续编码。默认 GOP 和 6 秒 GOP 各 380 帧，不按墙钟限速。其余实例各 8 帧，只检查配置、首个输出、码率更新和恢复默认。设置被拒绝或回读未知时保留原始结果，不能据此判定画质。新建 5 Mbps 实例单独验证重算，未模拟生产重建冷却。
- `--static-blur-contracts` 用实际 Host 生产循环和 1280×720 合成源，60 FPS 上限，20 Mbps。第 181 次变化后停住，不强制该帧成为关键帧。A/B 分别检查零帧和一帧，然后请求一次恢复，恢复前后各检查 350 ms 空闲。若编码器没有在指定位置输出关键帧则报告未覆盖。出队模拟立即写完，不涉及桌面、监听、网络或 Viewer。
- `--pipeline-metrics` 覆盖资格、纯指针取消、计数、时间戳错位、缺失 QP、窗口截断、缓冲状态、请求隔离、呈现批次和丢失整个补帧后的心跳恢复。`--weak-network-recovery` 和 `--quic-streams` 分别回跑 VideoStallChecks 和 QuicStreamChecks。

## 双机操作

两端运行 `./build.ps1` 生成匹配的桌面程序。使用专用测试会话，先在两端开启详细诊断，完全退出旧进程。选择标准 H.264、CBR、60 FPS、20 Mbps、自动 GOP、固定画质、1:1 显示。关闭自动画质与混合文字细化，保持相同的修复配置。记录两端提交、GPU 与驱动、实际分辨率和路径。

在两台电脑各自的 PowerShell 中指定同组大写字母。每次只启动本机对应角色，正常登录、核对指纹并批准。环境变量只传给该次启动的进程树，换组前退出它及其托盘进程。

```powershell
$role = 'Host'  # 另一台机器填 Viewer
$group = 'A'
$old = $env:RD_VIDEO_BLUR
try {
    $env:RD_VIDEO_BLUR = $group
    & "./build/desktop/Start-RelaxDesk-$role.cmd"
} finally {
    $env:RD_VIDEO_BLUR = $old
}
```

| RD_VIDEO_BLUR | 生效位置和条件 |
| --- | --- |
| 未设置、未知值 | 不注入实验参数。详细诊断下 Host 仍记录基线资格和编码窗口 |
| A | 记录两端数据，参数沿用基线 |
| B、B2 | Host 对合格 H.264 / HEVC 关键帧分别最多补 1、2 帧。新采集（含纯指针）、缓存失效、暂停、代次切换、刷新、积压或前帧尚未写完时取消。B2 需先满足设计中的追加条件 |
| C | Windows Viewer 只给本次请求的 VideoProfile 设置 GopSeconds=6 |
| D | Windows Viewer 只把本次初始请求码率改成 40 Mbps。先确认 LAN 余量和基线约束 |
| E1、E2、E3 | Host 先按原公式设置，媒体类型确定且确认标准 H.264 CBR 后分别请求 750、500、1500 ms。固定质量、峰值 VBR 及其回退、HEVC、AV1 和非默认 GOP 保留原值 |

C/D 要求 Viewer 初始 60 FPS、20 Mbps、默认 GOP。Host 的 B/E 要求协商上限 20 Mbps、默认 GOP。原有自动码率和修复预留可以降低实际目标。可靠视频路径的既有长 GOP 不启用 E。仅在两端详细诊断下做对照，禁止混用组别或旧的提前停止开关。退出实验进程并恢复原诊断级别后，正常启动即可返回默认行为。

在 Host 用浏览器打开 [固定负载](../../scripts/relaxdesk-motion.html)，地址末尾加 `?blur=S` 或 `?blur=M`，窗口全屏、100% 缩放。开始录屏后重新加载，保持前台。S 在 15 秒预热后每滚动 181 步静止 120 步，静止时计数文字也不重绘。M 以每秒 60 步连续滚动。两组各做至少两轮交替对照，M 每轮预热后持续至少 60 秒。STEP 是源图案编号，不能用作视频帧序号。实际绘制可能受浏览器和显示刷新率限制。

## 核对证据

按实验轮次分别保存两端 `%LOCALAPPDATA%\RelaxDesk\logs` 中的 host.log、viewer.log 和轮转文件。按各自的 correlation_id 划分会话，再用显示代次、视频代次和帧序号关联。记录 Viewer 的 first-frame、video_path、切换和 revision，UDP 标签本身不能确定中继或直连。

- `encoder_experiment` 记录实验配置。`encoder_rate_control` 按 instance 核对创建、预创建接管、重建、首次输出、原地成功和拒绝。Initial / Finalized 是两个缓冲快照，模式与均值在 Host 读取时获取。Live 给出当前回读。拒绝时的 target 是仍在使用的目标，另查 adaptive_bitrate 的尝试值。unknown 表示不可确认。
- `encoder_key_window` 的 gap_frames 按编码输出计，gap_ms 按 Host 墙钟间隔计。force 未知时不得归类为自然关键帧。窗口最多 250 ms 或 16 张后续输出。只对匹配提交统计耗时，按真实输出统计 QP。empty 表示没有后续帧。码率改变时截断窗口，保留同代 GOP 帧距。
- S 按 eligible=True 筛选后与回放复核是否真的停止。按 key 关联 encoder_refinement 的提交、matched 和输出字节，以及 encoder_refinement_sent 的成功写入。写入没有对应的 Viewer 样本时单列。不要把未关联输出算作零字节。
- `blur_present` 分批记录 Windows Viewer 的 `序号@距首次呈现提交的微秒数`。按相邻序号和本机时间标记缺帧、重复和超过 250 ms 的停顿。对照录屏判断低谷属于关键帧、后续帧还是其他区间。应用提交无法证明物理显示。Android 需单独采集呈现和录屏证据。
- `video_send_window` 统计成功写完的帧、载荷、含分片头和修复的应用层媒体字节、按写完时刻计算的 100 ms 滑动峰值和最大等待。部分失败、QUIC/TLS/IP 开销和真实发包峰值需用独立抓包核对。结合 adaptive_bitrate_output、video_progress、video_skip、quic_send_failed 和 quic_tail_refresh 保留拥塞、换路和未恢复样本。
- 按[弱网工具指南](WEAK-NETWORK-TESTING.md)校准 1 Mbps / 80 ms RTT / 1% 与 5 Mbps / 180 ms RTT / 5%。按设计第 6 节执行定向丢帧、恢复、鼠标、5 分钟空闲和功耗对照。报告各组有效样本数、S 恢复中位数/P95/最差、M/E 每分钟低谷次数和累计时长、K 与预测帧分项、冻结、输入、丢帧恢复、流量和资源。缺少仪表的功耗标未测。

## 本机记录

基线提交 `c1fb6bf0` 加本次实现，.NET SDK 11.0.100，Intel(R) Graphics 驱动 32.0.101.9033。仅本机合成路径。每个编码器每组一次，未对实际 LAN 画质做统计推断。

| 分组 | Microsoft 软件 H.264 MFT | Intel Quick Sync H.264 MFT |
| --- | --- | --- |
| S | A/B 均在第 181 帧自然出 K。B 多 1 帧、348 字节 | 同一停点，B 多 1 帧、41,666 字节。两端编码器均在强制恢复后回到空闲 |
| M | A/C 实际帧距 180/360，编码调用 P95 8.890/8.750 ms | A/C 实际帧距 180/360，编码调用 P95 7.325/7.320 ms。两种编码器各组 380 个输出均有 QP，时间戳错配为零 |
| E | E1 原地 20→5→20 Mbps 回读 1,875,000→468,750→1,875,000 字节 | 原地降至 5 Mbps 返回 S_FALSE，均值仍为 20 Mbps，保留 1,875,000 字节。新建 5 Mbps 实例回读 468,750 字节 |

两种编码器均回读默认 2,500,000、E2 1,250,000、E3 3,750,000 字节。1 Mbps / 500 ms 下回读 65,536 字节。最后一个新实例均恢复默认值。这些是属性契约检查。

没有配对双机的固定区域录屏、Android 实机和功耗仪表数据。S、M、E 的物理画质有效样本均为零，无法判定周期性模糊根因。D、B2 和 E 的视觉对照未满足前置条件。弱网真实输入、丢帧到正确显示、长期带宽和能耗仍待复测。所有候选保持关闭。
