# 弱网传输与文件调度

| 验收项 | 结果 |
| --- | --- |
| 标准画质在 1 Mbps 下按时完成传输 | 未通过 |
| 低码率直连 QUIC 在 1 Mbps 下始终保持视频路径 | 未通过 |

## 未测试

- 每个速率和路径分别完成前台、后台各三轮，每轮至少 60 秒。覆盖 RTT 150 ms、丢包 3% 的组合，验证长期剩余带宽利用率。
- 在网关链路上复测 1 GiB 和超过 4 GiB 的传输、跨 NAT 的 ICE、远端 Relay、蜂窝切换、系统回收与 dataSync 超时。
- 原生 QUIC 的自动降档和真实 500 Mbps 链路范围见[自动画质验收](NETLAB-ADAPTIVE.md)。

## 复测方法

需要具备隔离测试权限的 Linux 网关、已核对的 SSH 主机密钥、RelaxNetLab 私有配置（第二个地址为网关的 Tailscale IPv4）、Paramiko、Windows 原生依赖和项目已有的 libjuice。测试只在已信任的 RelaxNetLab 工作树上运行，网关会使用该目录中的 packet.py 创建隔离网络。避免在有其他测试占用端口时启动。脚本遇到空流量、缺失清理确认、文件不一致或检查时路径不符会失败。下列命令从 RelaxDesk 根目录运行，填写本机的 Tailscale IPv4。低码率和标准用例各自独立。完整批次会继续运行失败项之后的测试，最后报告未完成项。

```powershell
$peer = (tailscale ip -4).Trim()
$lab = Read-Host 'RelaxNetLab 仓库路径'
$native = "$PWD/build/native-roles/Release/RelaxDesk.Native.dll"
$env:RELAXDESK_ICE_LIBRARY = "$PWD/build/ice-libjuice-windows/juice.dll"
cmake --build build/native-roles --config Release --target RelaxDesk.Native
dotnet build src/RelaxDesk.Host -c Release -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.Tests -c Release -p:RelaxDeskIceTests=true -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.Smoke -c Release -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.Android.Tests -c Release
$smoke = 'src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll'
$matrix = 'src/RelaxDesk.Android.Tests/bin/Release/net11.0/RelaxDesk.Android.Tests.dll'
try {
    foreach ($cc in 'bbr','cubic','cubic','bbr') {
        $env:RELAXDESK_QUIC_VIDEO_CC = $cc
        & ./scripts/netlab/run.ps1 -Peer $peer -Lab $lab -Rate 20 -Delay 10 -Loss 1 -Command @('dotnet',$smoke,'--quic-large-frames',$native)
    }
    $env:RELAXDESK_QUIC_VIDEO_CC = 'bbr'
    & ./scripts/netlab/paths.ps1 -Peer $peer -Lab $lab
} finally {
    Remove-Item Env:RELAXDESK_QUIC_VIDEO_CC -ErrorAction SilentlyContinue
}
```

```powershell
try {
    $env:RELAXDESK_QUIC_VIDEO_CC = 'bbr'
    $env:RD_LAB_VIDEO = 'low'
    & ./scripts/netlab/paths.ps1 -Peer $peer -Lab $lab -Rates 1
} finally {
    Remove-Item Env:RD_LAB_VIDEO,Env:RELAXDESK_QUIC_VIDEO_CC -ErrorAction SilentlyContinue
}
foreach ($r in 1,2,5,20,100,500) {
    foreach ($loss in 0,1) {
        $delay = if ($loss) {30} else {4}
        & ./scripts/netlab/run.ps1 -Peer $peer -Lab $lab -Rate $r -Delay $delay -Loss $loss -Command @('dotnet',$matrix,'--qos-window')
    }
}
```
