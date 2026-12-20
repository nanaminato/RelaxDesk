# Android 后台会话与上传验收记录

测试日期为 2026-12-20。基线为 `e8c29ded`，使用 Windows x64、稳定 .NET SDK 11.0.100、Android workload 37.2.31。见[设计与协议](../design/ANDROID-BACKGROUND-UPLOAD-QOS.md)。以下按执行环境分别报告。

## SM-X510 实机，Android 16 / API 36

独立 Release 包 `com.relaxdesk.viewer.sessionqa`，未覆盖原应用。通过已授权的无线 ADB reverse，将设备本机端口转发至仅监听 Windows 回环地址的 `test-audio` 合成桌面。使用临时登录验证器、Android 设备证明、固定证书 TLS 和显式 Host 审批。UDP 附件未建成，日志为 TCP/TLS。原版应用同时有独立前台服务，未主动切断其网络。验收包和设备上的临时文件、端口映射均已清理。

| 操作 | 实际观测 |
|---|---|
| 拒绝通知、登录、上传后按 Home | 服务为前台 dataSync。PID 7451，后台 Host 进度从 11,294,450 到 42,929,294 字节，最终 134,217,728 字节。任务页可见已完成，返回桌面无需再次认证 |
| 横屏旋转 | dumpsys window 的 mRotation 为 1 → 3 → 1，PID 7451，返回后可操作。已恢复原 free 模式和 user_rotation 0 |
| 不保留活动 | 临时设置 always_finish_activities=1，再切换至任务页。系统记录为 STOPPED 且 mHaveState=true。返回无需重新认证，已恢复原 null 值。此项未观察到系统销毁，不能认定完整通过 |
| 进程终止 | 64 MiB 上传中通过 am stop-app 仅结束验收包。冷启动 PID 10045，显示已暂停约 0.38 MiB。重新登录后由用户确认，Host 记录恢复起点 709,059 字节。再次暂停时 Host 记录 4,877,111 字节。恢复完成，文件哈希一致 |
| Activity 实际销毁与重入 | 上传中通过 CLEAR_TOP 返回 MainActivity，任务栈只剩主页，Host 继续收取。打开同一电脑生成新 RemoteSessionActivity，PID 10045 和 Host 授权次数不变。原进度卡显示完成 |
| 离开桌面后继续传输 | 选择“继续传输”，本地测试代理关闭本次会话的 6 条 TCP 连接。Host 的会话标识变化，经新审批后首条上传进度为 30,892,879 字节。最终收到 67,108,864 字节，SHA-256 一致，随后验收包服务和 Host 会话退出 |
| Host 行为 | 观察到 video_quiet stage=video-pause 与 native_live_resources=0。未实测双 Viewer 隔离、实际声音输出或 WPF 进度窗口的视觉效果 |

三次均使用独立生成的全零文件，在设备用 sha256sum、Host 用 Get-FileHash 对比。128 MiB 摘要为 `254BCC3FC4F27172636DF4BF32DE9F107F620D559B20D760197E452B97453917`，两份 64 MiB 摘要均为 `3B6A07D0D404FAB4E23B6D34BC6696A6A312DD92821332385E5AF7C01C421351`。随机内容另由 TLS 多文件测试覆盖。

## Android 15 / API 35 模拟器

使用只读 Medium_Tablet x86_64、独立 Debug 包和同类回环测试 Host。允许通知，手动核对指纹。实机存在受保护的锁屏和另一活动服务，因此以下测试仅在隔离的模拟器上执行。

- 系统无密码锁屏显示 showing=true，Activity 进入 STOPPED，唤醒解锁后焦点回到远程会话，PID 4706 不变。
- 关闭 Wi-Fi 后恢复，默认网络 101 → none → 102，PID 4706、服务和 Host 审批保持不变。ADB 转发继续可用，验证的是健康路径不被误断。
- 在启动服务前缩短系统 dataSync 计时。ActivityManager 两次记录 `FGS (dataSync) timed out`，模拟器时间分别为 01:12:27.038 与 01:15:30.877。第二次配置 20,000 ms，1 GiB 上传中按 Home，服务退出，PID 7468 存活，独立任务页显示“后台传输已超时”、298.57/1024.00 MiB，Host 部分文件 315,822,328 字节。离线取消，再次认证后 UI 显示已取消，Host 部分文件已删除。另一次 384 MiB 上传在超时前完成。
- 测试后删除临时 device_config 覆盖并关闭只读模拟器。没有在真机上改动全局超时或断开 Wi-Fi。

实机覆盖的是本轮中间 Release 构建。之后优化了任务页刷新、暂停回执、调度和冲突处理，并重建 Release、复跑自动化。最终构建尚未逐项重复硬件矩阵。

## 自动化和协议

| 环境 | 结果与解释 |
|---|---|
| Android.Tests | 所有套件通过，含新增 15 项会话所有权、并发获取、尝试取消、代次、日志、优先级与取消检查，以及既有网络探测、输入、媒体和证书测试 |
| RelaxDesk.Tests --core | 30,991 项协议、访问与媒体检查；另有 Relay、真实固定证书 QUIC 堵塞流与回退测试。核心计数自身不涵盖 TLS 端到端 |
| Windows 文件契约 | 32 项根目录契约和 50 项旧版恢复契约通过。原 chunk-write 注入器依赖分开的头与载荷写入，现改在实际池化帧的头后截断，保持断线断言 |
| --durable-upload small | 0、17、4,194,311 字节。注入进度 ACK 丢失、结果丢失、不同设备、错误凭据、源变化、错哈希、暂停后同名冲突、重命名、覆盖再授权、重复取消和已提交后取消。没有遗留临时文件 |
| --durable-upload large | 1,073,741,824 和 4,294,967,419 字节均在 524,288 字节已持久化检查点继续，结果回执丢失后复查，最终长度和 SHA-256 一致。该测试使用真实磁盘与 TCP 回环、重建恢复存储实例，不含实际断电 |
| --mobile-uploads | 固定证书 TLS、设备签名、队列多文件轮转、暂停、离线取消、重读日志。一次运行恢复于 8,706,487 字节，合成视频 52 帧，173 个控制样本，控制 RTT P95 为 0.56 ms |
| --file-transfer / -udp / -auto | 旧路径上传下载、取消、空文件、并发音视频及 TCP → UDP 切换均通过，三次控制 RTT P95 分别为 0.65、0.76 和 0.56 ms。合成夹具无 OS 剪贴板，忽略了格式严格匹配的可选剪贴板不可用通知 |
| --quic-datagram-impairment | 独立视频探针，8 KiB 和 64 KiB 无丢包均 50/50。每 100 个下行 UDP 包丢 1 个时分别 47/50、21/50，64 KiB 帧交付 P95 为 1118.60 ms。弱网大帧仍有显著风险，此项未测上传控制 RTT |

大文件 SHA-256 依次为 `C58C9B8CEFEAD59F9146A519B7E4517626C4BFCD7FF9703AF5684454B979342E` 与 `2A750DF151766C3BF170645CF8EFC208027F8F86C0A7DA5C12128901C5CC1CF1`。

## 稳态调度器测量

[原始 CSV](android-background-qos-20261220.csv) 来自两条真实本机 TCP 连接和应用层共享出口模型。每档 24 个空载 ping，8 ms 档预热 240 个 ping，60 ms 档预热 80 个，随后各测 96 个带载 ping。排队为 OutgoingControlQueue 入队到单写者取出；额外 RTT 为两组 P95 之差，负值保留采样噪声。模型每第 100 个应用帧增加一轮延时来模拟重传，不等同于真实 1% IP 丢包。吞吐采用接收字节计数，未包含磁盘、TLS、Android 渲染或协议检查点成本。Windows 测试临时申请 1 ms 定时精度，结束后归还。该轮与部分其他回归并行。

| Mbps | 模型 RTT ms | 每 N 帧延迟一次，0 关闭 | 排队 P95 ms | 空载 P95 ms | 带载 P95 ms | 增量 ms | 文件 Mbps |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 8 | 0 | 0.014 | 9.00 | 24.09 | 15.09 | 0.985 |
| 1 | 60 | 100 | 0.011 | 60.59 | 69.50 | 8.91 | 0.955 |
| 2 | 8 | 0 | 0.010 | 8.56 | 27.46 | 18.90 | 1.984 |
| 2 | 60 | 100 | 0.011 | 60.54 | 69.18 | 8.63 | 1.902 |
| 5 | 8 | 0 | 0.012 | 8.64 | 24.43 | 15.79 | 4.974 |
| 5 | 60 | 100 | 0.013 | 60.57 | 69.20 | 8.63 | 4.799 |
| 20 | 8 | 0 | 0.013 | 8.60 | 18.61 | 10.01 | 19.956 |
| 20 | 60 | 100 | 0.014 | 60.75 | 67.21 | 6.46 | 19.012 |
| 100 | 8 | 0 | 0.011 | 8.51 | 13.10 | 4.58 | 97.669 |
| 100 | 60 | 100 | 0.012 | 66.38 | 65.26 | -1.12 | 88.187 |
| 500 | 8 | 0 | 0.013 | 8.50 | 10.45 | 1.95 | 167.876 |
| 500 | 60 | 100 | 0.013 | 61.03 | 62.07 | 1.04 | 147.552 |

本模型中排队 P95 最大 0.014 ms，额外 RTT P95 最大 18.90 ms。20 MiB/s 对应 167.77 Mbps，短窗口可能略超出平均值。初始预算仅 512 KiB/s，预热前一次短采样中 500 Mbps、8 ms 档仅约 9.84 Mbps。不能以稳态样本推断短文件性能，也不能据此宣称物理链路达到目标。

## 如何复跑

在仓库根目录使用 PowerShell。Windows 原生组件需与当前 ABI 一致。Android 使用项目现有原生构建脚本准备 ICE、QUIC、Opus 与许可证。本次环境没有标准 build/android-native 目录，复用了本机既有 `build/android-tablet-20261219-210902` 角色 APK 中的三份 arm64-v8a 共享库和对应声明，暂存于 `artifacts/durable/native`。未复用旧的托管代码。验收独立包使用额外的 `-p:ApplicationId=com.relaxdesk.viewer.sessionqa`。

```powershell
$native = "$PWD/build/native-roles/Release/RelaxDesk.Native.dll"
$hostExe = 'src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.exe'
dotnet build src/RelaxDesk.Host -c Release -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.HostShell -c Release
dotnet build src/RelaxDesk.Viewer -c Release
dotnet build src/RelaxDesk.Smoke -c Release -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.Android -c Release -r android-arm64 -p:SkipProbeAssetCheck=true -p:RelaxDeskRequireIce=true -p:RelaxDeskRequireOpus=true -p:RelaxDeskMobileNativeDir="$PWD/artifacts/durable/native"
& ./scripts/verify-android-ice-package.ps1 -Apk src/RelaxDesk.Android/bin/Release/net11.0-android37.0/android-arm64/com.relaxdesk.viewer.probe-Signed.apk -ReadElf "$env:ANDROID_HOME/ndk/30.0.16248370/toolchains/llvm/prebuilt/windows-x86_64/bin/llvm-readelf.exe"
dotnet run --project src/RelaxDesk.Tests -c Release -- --core
dotnet run --project src/RelaxDesk.Android.Tests -c Release
dotnet run --project src/RelaxDesk.Android.Tests -c Release --no-build -- --qos-matrix
foreach ($mode in 'small','large') {
    dotnet run --project src/RelaxDesk.Smoke -c Release --no-build -- --durable-upload artifacts/durable $mode
}
foreach ($mode in '--file-root-contracts','--file-resume-contracts') {
    dotnet run --project src/RelaxDesk.Smoke -c Release --no-build -- $mode artifacts/durable
}
foreach ($mode in '--mobile-uploads','--file-transfer','--file-transfer-udp','--file-transfer-auto') {
    dotnet run --project src/RelaxDesk.Smoke -c Release --no-build -- $hostExe $mode artifacts/durable
}
dotnet run --project src/RelaxDesk.Smoke -c Release --no-build -- --quic-datagram-impairment $native
```

## 弱网续测

本节下方列出首次验收时的待测项。后续已执行 [RelaxNetLab 网关、QUIC 对照、六档带宽与 Android 实机复测](NETLAB-QOS.md)，仍需补齐高延迟、多轮长测和物理网络切换。

## 仍待实机验收

1. 在专用设备上安装相同独立包，Windows Host 选择空测试目录，核对证书并批准设备。启用诊断，记下 PID、generation、file_path、control_path。分别允许和拒绝通知。长按修饰键和鼠标键后切后台、锁屏再返回，验证无卡键、无历史输入，第一张新帧可解码，其他 Viewer 不受影响。
2. 从开发者选项打开“不保留活动”。上传中切换任务页，确认 dumpsys activity 的旧 Activity 已销毁，返回时核对同一服务、同一连接和连续进度。恢复原选项。另用 `adb shell am stop-app --user 0 com.relaxdesk.viewer.sessionqa` 验证冷启动必须确认恢复。
3. 仅在独立 API 35+ 设备先记录 `adb shell device_config get activity_manager data_sync_fgs_timeout_duration`。在新启动服务前运行 `adb shell device_config put activity_manager data_sync_fgs_timeout_duration 20000`，上传 1 GiB 后按 Home，观察 ActivityManager 的 FGS timed out、服务退出、任务暂停、无 ANR。恢复原值，原值为 null 时使用 `adb shell device_config delete activity_manager data_sync_fgs_timeout_duration`。回前台重新认证再恢复或取消。
4. 使用支持蜂窝网络的手机、两台真实 Windows/Android 设备和隔离网关。禁用测试端口转发，先验证流量确实经过预期 Direct、Tailscale、P2P 和 Relay。单独执行 Wi-Fi → 蜂窝 → Wi-Fi、VPN 撤换、移除默认路由、只断文件流、损坏根目录身份、撤权、错误证书和 Host 主动结束。用户暂停不得自动恢复。旧版二进制需双向配对验证基础传输。
5. 网关分别施加 1、2、5、20、100、500 Mbps，RTT 8、60、150 ms，独立丢包 0%、1%、3%。每组至少三轮，记录空载和前后台上传各 60 秒的原始入队、写出和 pong 样本，在网关核实实际丢包、字节与路径。分别计算排队 P95、带载与空载 RTT P95 差和稳定吞吐。未完成此矩阵前，10 ms 与 30 ms 仍为目标。
6. 用虚拟文件提供器和可定位文件分别测试 URI 授权失效、暂存空间不足、源文件改写、4 GiB 以上内容、同名冲突和重复取消。分别在检查点前后、最终移动前后强制终止测试 Host，再启动同身份同目录的 Host，验证旧凭据不能跨设备或目录使用，最终文件与 SHA-256 一致。
