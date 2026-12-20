# Android 后台会话与上传

| 验收项 | 结果 |
| --- | --- |
| 拒绝通知权限后切到后台继续上传 | 通过 |
| 横屏旋转、销毁并重建会话页面后继续操作 | 通过 |
| 进程终止后暂停，重新认证并确认后按断点续传 | 通过 |
| 离开桌面后继续传输，断线重新获批后完成并退出 | 通过 |

## 未测试

验收以[后台会话与上传调度](../design/ANDROID-BACKGROUND-UPLOAD-QOS.md)为准。任务页、暂停回执、调度和冲突处理调整后的完整回归，以及双 Viewer 隔离、声音输出和 WPF 进度窗口仍需验证。

1. 在专用设备上安装独立验收包，Windows Host 选择空测试目录，核对证书并批准设备。启用诊断，记下 PID、generation、file_path、control_path。分别允许和拒绝通知。长按修饰键和鼠标键后切后台、锁屏再返回，验证无卡键、无历史输入，第一张新帧可解码，其他 Viewer 不受影响。
2. 从开发者选项打开“不保留活动”。上传中切换任务页，确认 dumpsys activity 的旧 Activity 已销毁，返回时核对同一服务、同一连接和连续进度。恢复原选项。另用 `adb shell am stop-app --user 0 com.relaxdesk.viewer.sessionqa` 验证冷启动必须确认恢复。
3. 仅在独立 API 35+ 设备先记录 `adb shell device_config get activity_manager data_sync_fgs_timeout_duration`。在新启动服务前运行 `adb shell device_config put activity_manager data_sync_fgs_timeout_duration 20000`，上传 1 GiB 后按 Home，观察 ActivityManager 的 FGS timed out、服务退出、任务暂停、无 ANR。恢复原值，原值为 null 时使用 `adb shell device_config delete activity_manager data_sync_fgs_timeout_duration`。回前台重新认证再恢复或取消。
4. 使用支持蜂窝网络的手机、两台真实 Windows/Android 设备和隔离网关。禁用测试端口转发，先验证流量确实经过预期 Direct、Tailscale、P2P 和 Relay。单独执行 Wi-Fi → 蜂窝 → Wi-Fi、VPN 撤换、移除默认路由、只断文件流、损坏根目录身份、撤权、错误证书和 Host 主动结束。用户暂停不得自动恢复。旧版二进制需双向配对验证基础传输。
5. 网关分别施加 1、2、5、20、100、500 Mbps，RTT 8、60、150 ms，独立丢包 0%、1%、3%。每组至少三轮，记录空载和前后台上传各 60 秒的原始入队、写出和 pong 样本，在网关核实实际丢包、字节与路径。分别计算排队 P95、带载与空载 RTT P95 差和稳定吞吐。未完成此矩阵前，排队 P95 ≤ 10 ms 和额外 RTT P95 ≤ 30 ms 仍为目标。
6. 用虚拟文件提供器和可定位文件分别测试 URI 授权失效、暂存空间不足、源文件改写、4 GiB 以上内容、同名冲突和重复取消。分别在检查点前后、最终移动前后强制终止测试 Host，再启动同身份同目录的 Host，验证旧凭据不能跨设备或目录使用，最终文件与 SHA-256 一致。

更多场景见[弱网传输](NETLAB-QOS.md)和[自动画质](NETLAB-ADAPTIVE.md)。

## 如何复跑

从仓库根目录运行。先按 [Android 构建指南](../guides/ANDROID-VIEWER.md)准备原生库和许可证。将 `$native` 和 `RelaxDeskMobileNativeDir` 指向对应构建目录。独立验收包可另加 `-p:ApplicationId=com.relaxdesk.viewer.sessionqa`。

```powershell
$native = "$PWD/build/native-roles/Release/RelaxDesk.Native.dll"
$hostExe = 'src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.exe'
dotnet build src/RelaxDesk.Host -c Release -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.HostShell -c Release
dotnet build src/RelaxDesk.Viewer -c Release
dotnet build src/RelaxDesk.Smoke -c Release -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.Android -c Release -r android-arm64 -p:SkipProbeAssetCheck=true -p:RelaxDeskRequireIce=true -p:RelaxDeskRequireOpus=true -p:RelaxDeskMobileNativeDir="$PWD/build/android-native"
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
