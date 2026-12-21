# RelaxNetLab 实机视频实验

基准 58dec723，Windows x64 .NET 11.0.100，三星 SM-X510 Android 16，独立 Linux N90。每次只启动一个限时网关实例。Windows Host 和 Windows 测试接收器在同一台机器，两端包都通过外部网关。平板通过 Wi-Fi 连接网关。均使用真实 TLS 登录、固定证书、临时密码和受控端批准，MsQuic Datagram 承载，H.264 硬件编码 1640×640。无上传。固定测试图形源，不采集用户桌面或输入。

Windows 采用 MediaDecoder 和 D3D11Renderer，单独的 WPF HWND 统计成功 Present。Android 测试包复用 BoundedAvcQueue、LiveVideoDecoder，统计 c2.exynos.h264.decoder 交给 Surface 的不同帧。使用测试循环，不包含完整产品 UI、物理屏幕扫描或输入延迟。平板 Auto 预检两次未保持同一路径，均未计入，以强制 UDP 重跑。各轮从收到首帧后开始计时，含解码器启动和尾段。以整轮最近秩计算分位数，超过 100 ms 的多余间隔之和除以时长为冻结占比。网关 trace 只含首部统计，表中总字节为 N90 私有回环双向 TCP/UDP 载荷，含建连和重传，未含链路头与外层隧道。独立随机丢包轮次不共享随机种子。仅用于筛选，不满足长测验收。

## 复现

按 [NetLab 环境说明](../acceptance/NETLAB-QOS.md) 准备网关配置和原生库。用专用平板和自有调试签名，仅测试包消耗 run-as 私有目录中的一次性配置，不使用现有应用登录数据。需要 Android 原生库的 arm64-v8a 及 notices，按环境指定绝对路径。

```powershell
dotnet build src/RelaxDesk.Host -c Release
dotnet build src/RelaxDesk.Tests -c Release -p:RelaxDeskIceTests=true
dotnet build src/RelaxDesk.Android -c Debug -r android-arm64 -p:VideoLab=true -p:SkipProbeAssetCheck=true -p:RelaxDeskMobileNativeDir=$nativeDir -p:EmbedAssembliesIntoApk=true
adb -t $transport install --user 0 -r src/RelaxDesk.Android/bin/Debug/net11.0-android37.0/android-arm64/com.relaxdesk.viewer.videolab-Signed.apk
$mobile = @{GatewayLan=$gatewayLan; Tablet=$tabletLan; AdbTransport=$transport}
foreach ($window in 0,5) {
    ./scripts/netlab/video.ps1 -Peer $peer -Rate 20 -Window $window -TailDelay 2
    ./scripts/netlab/video.ps1 -Peer $peer -Rate 5 -Loss 1 -Window $window -TailDelay 2 @mobile
}
```

$peer 为 Windows Tailscale IPv4。使用 -Verbose 查看各轮日志位置。测试完成后可用 `adb -t $transport uninstall com.relaxdesk.viewer.videolab` 删除独立测试包。每轮报告须同时满足 packetCleanup、双向非空、trace 无截断和无采集丢失。手动复核视频路径未变，失败轮次单列。无 -TailDelay 时只经过真实网关。指定 2 时在 QUIC 解密后挑选序号模 30 为 10 的预测帧尾片，等后继尾片到达再延迟约 2 ms 释放。此人为乱序单独报告，不能当成网关自然乱序率。网关自身固定双向延迟 10 ms。

## PR 2 乱序窗口和呈现

每轮 14 秒，30 FPS、目标 2 Mbps。箭头左侧关闭，右侧窗口 5 ms。混合组为 5 Mbps、1% 随机丢包加受控乱序。20 Mbps 仅受控乱序。

| 实验 | 双向字节 | 帧数 | 冻结 % | P99 ms | 请求数 |
|---|---|---|---|---|---|
| Windows 干净 | 4428679 → 4439462 | 421 → 420 | 0.04 → 0 | 36.9 → 36.8 | 0 → 0 |
| Windows 乱序 | 4452307 → 4435558 | 362 → 408 | 7.59 → 0 | 173.8 → 70.0 | 14 → 0 |
| Windows 混合 | 4519280 → 4503328 | 258 → 300 | 23.06 → 15.85 | 233.4 → 205.5 | 35 → 23 |
| Android 乱序 | 5494908 → 5476929 | 373 → 410 | 5.84 → 2.50 | 150.7 → 122.0 | 14 → 2 |
| Android 混合 | 5488269 → 5479517 | 303 → 311 | 11.63 → 11.72 | 172.5 → 186.6 | 34 → 32 |

混合组下行实际丢包数 Windows 为 39 → 37，Android 为 50 → 53。平板 25 次等待只挽救 5 帧，实际最长等待 7.3 ms，超过名义窗口。两端均不默认开启。

Windows 乱序组补齐 14 个缺口后仍有 14 次忙碌。新增实验在已有媒体读取进行时给最新未提交画面一次 12 ms 后的重试机会。媒体先到则优先处理新帧，隐藏或遮挡不触发。Viewer 仅随原乱序实验启用，夹具通过 `$env:RD_VIDEO_RETRY='1'` 复测。两轮分别 4431919、4442490 字节，各挽回 14 次呈现，408 → 422 帧，P99 为 70.52、69.73 ms。没有固定播放等待。计数包含启动积压，不能用 422/14 证明持续 30 FPS。未测输入响应或真实显示。

## PR 4 选择性预测帧修复

以 828ae448 为基线，在同一夹具内使用 `-Rate 5 -Loss 1 -PredictionRepair 0`、3、6。每轮 14 s，窗口、重试和人工乱序关闭。H.264 目标依次为 2.00、1.94、1.88 Mbps。新能力 video-prediction-xor8-lab-v1 只在 test-clipboard-files 下由双方显式协商，依赖原有关键帧保护。RDX2 只修复 2–8 片的标准视频预测帧，按实际编码载荷积攒最多两包信用，逐包扣除完整校验数据报大小。旧端不申请、默认不发送，不做补发。QUIC、关键帧冗余与外部流量开销另查网关计数。仅为实验，未接入实时拥塞减冗余。

|轮次|下行丢包|双向字节|修复 / 提交|请求|帧数|>100 ms 次|P99 ms|冻结 %|
|---|---|---|---|---|---|---|---|---|
|wfec0|25|4516245|0|20|321|21|212.04|14.88|
|wfec6|42|4444969|16 / 未采集|15|345|15|208.18|11.44|
|wfec6b|34|4403168|10 / 未采集|17|339|17|203.82|11.91|
|wfec0b|41|4507371|0|28|296|28|235.86|19.07|
|wfec3|38|4483598|4 / 3|22|318|21|212.34|16.12|
|wfec6c|35|4431418|16 / 12|11|365|12|209.97|8.88|
|wfec0c|46|4485884|0|30|275|31|241.31|21.55|
|afec0|49|5537628|0|27|319|32|173.05|11.72|
|afec6|42|5443832|11 / 9|15|371|25|151.85|5.37|
|afec3|30|5467503|3 / 2|20|356|29|146.02|6.55|
|afec6b|53|5453723|10 / 10|20|355|29|148.38|8.11|
|afec0b|32|5479097|0|22|344|30|156.52|6.73|

w 为 Windows，a 为平板。末次 RTT 24.6–27.4 / 28.2–35.0 ms，接收队列丢弃均为 0。0 → 6% 的平均冻结占比 Windows 18.50 → 10.74%，Android 9.23 → 6.74%。平均有效 FPS 分别 21.24 → 24.98、23.68 → 25.93。长间隔折算每分钟 114.3 → 62.9、132.9 → 115.7。Android 第二对冻结恶化，实际下行丢包多 21 个。3% 只有一轮。未验证文字质量、低带宽拥塞、长期热状态或连续两片以上同时丢失时的实机收益，不能据此默认启用。首四轮仅有修复总数，其余按呈现帧号求交集。自动化覆盖 H.264/HEVC 首尾片、逆序、旧端忽略、两片同失和连续预算上限。
