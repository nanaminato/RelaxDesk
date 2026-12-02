# 内置麦克风重定向

## 当前可运行范围

当前交付是 Windows 音频基础和可执行回环验证。Windows WASAPI 可以枚举输入设备、选择默认通信麦克风或指定端点，并请求共享模式 48 kHz 单声道 PCM16。采集工作器按需创建，在设备失效时有限重试，并支持切换设备、调整码率、静音、增益和峰值。源端按 20 ms 编帧，默认 Opus 32 kbit/s。发送队列容量为两帧，已经排队超过 100 ms 的样本丢弃。接收缓冲最多六帧，播放前等待两帧。延迟过久或重复到达的帧丢弃，最多连续补偿三帧，之后送静音。回环使用证书固定的 TLS 与合成接收器。Host 侧授权模型要求双方分别确认，并将一次性附件票据绑定到已认证控制会话、Windows Session ID、用户 SID 与登录 LUID。票据八秒内有效。撤销后停止接收器输出，接收器清理结束后才可将端点租给下一连接。当前测试验证了应用层生命周期，Windows 音频设备读端隔离仍需验证。

当前代码没有向正式连接协商麦克风能力，Viewer 和 Host 安装包不包含 Opus 或虚拟麦克风组件。现有系统音频继续使用自己的通道和 PCM 流。Android 当前只消费 Host 系统声音，按 Windows 验收通过后再扩展 Android 收音的顺序推进。

## Host 设备与会话边界

SysVAD 适合作为了解 Windows 音频端点与 PortCls WaveRT 的参考。正式设备只需一个采集端点，不需要示例的扬声器、音效和虚拟测试音。设备名为 RelaxDesk Virtual Microphone。签名的 INF、CAT 和设备驱动应单独分发于 Host 部件。 [Microsoft SysVAD 示例](https://github.com/microsoft/Windows-driver-samples/tree/main/audio/sysvad)

全局可见设备的生产者授权和读端授权分别验证。Service 从已验证的本机连接令牌取得 Windows 用户 SID、AuthenticationId 和 Session ID，把单会话租约绑定到已批准连接和当前采集代次。驱动的数据入口仅接受经验证的生产者。读端需要独立证明原始音频客户的授权身份。AudioSrv 或 audiodg 的代理身份、设备 DACL、单个当前活动会话或 WTS 枚举结果都不能单独证明应用读端隔离。若无法验证读端隔离，拒绝激活并输出静音。锁屏、用户切换、MSTSC 切换、租约失效和异常断开需要使驱动独立清空缓冲并回到静音。

后续用现有会话票据和 TLS 附件机制建立独立的 Viewer → Host 麦克风流。Host 的本机授权与 Viewer 的本次显式开启共同允许采集。停止、重连和更换目标会话使旧代次失效。码率反馈与设备状态回报走已有控制消息，Opus 载荷不进入控制、画面或系统声音队列。

## 验证方式

```powershell
git clone --depth 1 --branch v1.6.1 https://github.com/xiph/opus.git build/opus/source
./scripts/build-microphone-opus.ps1
dotnet build RelaxDesk.sln -c Release --artifacts-path build/microphone -p:RelaxDeskOpusDirectory="$PWD/build/opus/codec"
./build/microphone/bin/RelaxDesk.Tests/release/RelaxDesk.Tests.exe --microphone-contracts
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --microphone-opus
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --microphone-devices
```

唯一新增的编解码依赖是 Xiph libopus 1.6.1。脚本核对官方标签的提交并保留上游 BSD 许可和随附声明。Opus 仅通过指定路径复制至测试产物。 [官方发布和源码](https://opus-codec.org/downloads/)

## 本次实测

Windows Server 2022 Standard，构建 20348，.NET 11 Release。2,000 个合成 20 ms 帧的编解码耗时 P95 为 0.051 ms，测试进程累计 CPU 时间为 109.4 ms，Opus 平均净载荷为 32.4 kbit/s。单次固定证书 TLS 回环从第一帧发送到测试接收器首次输出非静音用了 25.5 ms。测试进程工作集为 42.1 MiB。数据未包含真实麦克风、驱动和应用开销。

同一工作区的基线与本次 Release 相比，Core 从 862,208 增至 868,864 字节，Windows 平台库从 550,912 增至 570,880 字节，合计增加 26,624 字节。开发用 x64 Opus DLL 为 617,472 字节。没有虚拟端点驱动或可验收安装包，因此没有正式安装包体积对比。

## 设备与发布验收

| 验收项 | 当前状态 |
| --- | --- |
| Home、Pro、Server 上浏览器、录音工具和会议软件识别设备 | 虚拟端点及实机验收待完成 |
| Host 无物理声卡或麦克风 | 当前 Server 可枚举到零个真实采集端点。虚拟设备验收待完成 |
| Windows 多用户、MSTSC 断开与快速用户切换 | 需验证第二个用户、同一 SID 的第二个登录和旧代次读端都读不到前一个会话的音频 |
| 连接中开启、切换、拔插、隐私权限撤销及异常退出 | 需在带物理输入设备的机器和已签名虚拟驱动上执行 |
| 弱网、回声、与系统声音和画面同时运行、CPU、增量内存和实际延迟 | 合成帧与循环编解码已有数据。需要真实会话的启用和关闭对照 |
| 首次按需安装、升级、卸载、重启及正式安装包对比 | 需独立驱动包和正式签名产物。目前没有可安装的虚拟驱动 |
| Android 到 Windows | Windows 端验收后实施 |

本机 Windows SDK 缺少 Windows Driver Kit 的头文件和内核库，当前工作区也没有 Microsoft 签名的设备驱动包。正式 Windows Server 驱动需要通过 HLK 并由 Microsoft 硬件签名流程签名。客户端与 Server 可统一沿用 HLK 线路。 [WDK](https://learn.microsoft.com/windows-hardware/drivers/download-the-wdk) · [驱动签名选项](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings)
