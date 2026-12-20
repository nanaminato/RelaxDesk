# 自动画质与控制延迟

| 验收项 | 结果 |
| --- | --- |
| Android 直连 QUIC 在 1 Mbps 下完成首帧、自动降档和上传校验 | 通过 |
| 1 Mbps Relay 上传期间额外 RTT P95 不超过 30 ms | 未通过 |
| 2 Mbps 直连 TCP 与 5 Mbps Relay 每轮额外 RTT P95 均不超过 30 ms | 未通过 |

## 未测试

- 实际 500 Mbps 链路和文件 20 MiB/s 上限。网关的整形值仅代表上限。
- 移动端 P2P、Relay、公网 NAT、持续大文件、锁屏和 dataSync 超时。见[后台上传](ANDROID-BACKGROUND-UPLOAD.md)。

## 复测方法

按[网关准备步骤](NETLAB-QOS.md)设置 `$lab`、`$peer` 和原生库。用 `tailscale ping` 确认直连，检查实际出口协商速率。验证 500 Mbps 前，先在同一路径关闭整形和应用限速，确认持续吞吐超过 500 Mbps。`capacity.py` 保留文件限速，不能证明此前提。

```powershell
$env:RD_LAB_CAPTURE = "artifacts/repeat/trace"
New-Item -ItemType Directory -Force $env:RD_LAB_CAPTURE
$env:RELAXDESK_ICE_LIBRARY = "$PWD/build/ice-libjuice-windows/juice.dll"
$env:RELAXDESK_QUIC_VIDEO_CC = "bbr"
$env:RD_LAB_VIDEO = "auto"
$matrix = "src/RelaxDesk.Android.Tests/bin/Release/net11.0/RelaxDesk.Android.Tests.dll"
foreach ($round in 1..3) {
    foreach ($rate in 1,2,5,20,100,500) {
        & ./scripts/netlab/run.ps1 -Peer $peer -Lab $lab -Rate $rate -Delay 4 -Loss 0 -Command @("dotnet",$matrix,"--qos-window") |
            Tee-Object -Append artifacts/repeat/matrix.log
    }
}
foreach ($round in 1..5) {
    & ./scripts/netlab/paths.ps1 -Peer $peer -Lab $lab -Rates 2 -Modes Direct | Tee-Object -Append artifacts/repeat/sessions.log
    & ./scripts/netlab/paths.ps1 -Peer $peer -Lab $lab -Rates 5 -Modes Relay | Tee-Object -Append artifacts/repeat/sessions.log
}
& ./scripts/netlab/paths.ps1 -Peer $peer -Lab $lab -Rates 1 | Tee-Object -Append artifacts/repeat/sessions.log
python scripts/netlab/analyze.py artifacts/repeat/sessions.log $env:RD_LAB_CAPTURE
```

使用独立测试平板复验时，Windows 侧准备已审批的临时测试帐户和独立文件目录，设置 `RELAXDESK_QUIC_PORT_RANGE=48200`，用 Host 的 `--shell --file-root <目录> 127.0.0.1 49327 test-audio` 模式加载临时验证器。按项目的原生打包说明安装独立 QA 包，启用诊断和自动画质。将 RD_LAB_LAN 和 RD_LAB_TABLET 分别设为同一受信任私有 /24 内网关和平板的 IPv4。执行以下命令后在 31 秒内从指定平板连接网关的 48200，核验证书，批准会话，使用系统选择器上传预先核对过 SHA-256 的文件。

```powershell
& ./scripts/netlab/run.ps1 -Peer $peer -Lab $lab -Rate 1 -Delay 10 -Loss 1 -Port 48358 -Command @("python","scripts/netlab/mobile.py")
```

核对各通道路径、画质代次、首次呈现和文件摘要。测试后关闭网关和测试 Host，清理独立应用、样本和环境变量。
