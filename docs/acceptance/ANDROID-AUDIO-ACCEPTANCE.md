# Android 真机音频验收

## 环境与采集

使用支持蜂窝数据的 ARM64 Android 真机、同一 Windows Host 和可在两条网络上访问的设备 ID 或 Host 地址。通过 USB ADB 采集，保持 USB 共享网络关闭。Wi-Fi 版平板可测试同网段 QUIC 和 Wi-Fi 故障，但不能代替 Wi-Fi ↔ 蜂窝测试。保持 Viewer 前台，关闭自动锁屏。记录 Host 和 APK 提交、手机型号、Android 版本、音频输出设备、测试内容及网络类型。录制外部声画时保持同一音频路由。

用项目现有 Android NDK 脚本构建 `arm64-v8a` 的 QUIC/ICE 和 Opus。构建 APK 时传入 `RelaxDeskRequireIce=true`、`RelaxDeskRequireOpus=true` 与 `RelaxDeskMobileNativeDir`，并使用 `scripts/verify-android-ice-package.ps1` 校验最终包的 QUIC 原生导出。测试设备有既有 Viewer 时，可用 `-p:ApplicationId=com.relaxdesk.viewer.acceptance` 生成独立安装的验收 APK。安装后在「设置 → 诊断」启用日志，音质选自动、画质选标准。必须从首个音频写入日志确认 `transport=QUIC-Datagram`，视频 UDP 自身不足以证明音频 Datagram 生效。

局域网或异地测试使用正常 Host 登录和本机审批。合成 Host 只绑定回环。可用 `scripts/test-android-emulator.py --usb-audio-device --api 36 --quic-host <Host.dll> --require-opus-audio --audio-hold-seconds 75`（同时指定 APK、ADB、AAPT 和串号）经 USB TCP 测真实手机端的 AudioTrack 和诊断。该模式使用一次性 USB 转发，结束时撤销，不用于判断 UDP 或换网。

USB 端可复制执行以下命令。每个测试使用唯一 run ID。脚本不会清理 logcat 或更改手机网络。

```powershell
$adb = "$env:ANDROID_HOME/platform-tools/adb.exe"
& $adb devices -l
$device = '<ADB_SERIAL>'
$run = 'android-audio-001'
$collector = 'scripts/test-android-audio-acceptance.py'
python $collector record --adb $adb --serial $device --run $run --output "build/$run.log" --seconds 3900
```

另一个终端用同样的变量，标记各阶段。每个 run 允许一对稳态标记和一对切网标记，重复测试使用新 run ID。采集完成后，脚本输出按会话关联 ID 分组的增量、路径和音频事件。无人值守时可给 record 传入一个尚不存在的 `--stop-file` 路径，测试结束后创建该文件，采集器便写入结束标记并收尾。没有标记或没有数据的阶段不能判定通过。

```powershell
python $collector mark --adb $adb --serial $device --run $run steady-start
python $collector mark --adb $adb --serial $device --run $run steady-end
python $collector mark --adb $adb --serial $device --run $run switch-start
python $collector mark --adb $adb --serial $device --run $run switch-end
# 在采集终端按 Ctrl+C 正常收尾，或等待时限结束。
python $collector report --run $run "build/$run.log" > "build/$run.json"
```

## 测试顺序

| 测试 | 执行方法 | 判定和记录 |
| --- | --- | --- |
| 60 分钟稳态 | 持续播放有运动、双声道背景声及同步视听脉冲的同一素材。完成审批、确认音频 Datagram 首写后开始标记。 | 稳态内至少一个完整小时，单一会话关联 ID，音频样本持续采集。记录校正 ppm、设备时间戳观测次数、音频写入、视频提交与控制 Pong 的进展。记录播放断点及任何设备恢复。 |
| Wi-Fi → 蜂窝 | 连续播放 30 秒后，在切换前打标记；使用手机系统界面关闭 Wi-Fi，确认蜂窝接管。保留可达的控制或 Relay 路由。等待音频可靠路径首写和 Datagram 回升，或记录达到 90 秒后的路径。 | 记录回退、回升、视频路径与控制路径、恢复前后关联 ID。旧 QUIC 连接失效后，可通过同会话新恢复的 QUIC 连接回升。若出现新关联 ID，记为一次会话重建，不能算同会话连续。 |
| 蜂窝 → Wi-Fi | 新 run，顺序对调。切到已预配置的 Wi-Fi 后等待同样窗口。 | 重复至少三组。完整换网会同时影响控制、视频和音频，需单独记录实际停顿与会话重建次数。 |
| UDP 单独不可用 | 在可控路由器上仅屏蔽会话 UDP，保留 TCP，持续至少 20 秒以覆盖首轮失败探测，然后解除屏蔽。 | 同会话内应先出现可靠音频首写，再出现一次 Datagram 首写。失败探测期间可靠音频仍有写入，恢复后再注入小于两秒的短时 UDP 中断，确认未频繁切换。 |
| 仅 Wi-Fi 设备 | 用同一脚本完成稳态与 UDP 单独不可用。若准备了两张 Wi-Fi 网络，可测 Wi-Fi → Wi-Fi 路由变化。 | 清楚注明没有蜂窝能力。关闭唯一 Wi-Fi 导致全部路径失联，只能验证断网恢复。 |

每次转移附近检查 `video_age_ms`、`pong_age_ms` 和 `telemetry_gap_ms`。播放有持续动作时，若视频最大软件提交间隔超过 1 秒、最近匹配 Pong 的年龄超过 8 秒（Android 心跳周期为 5 秒）、采集间隔超过 8 秒，或会话关联 ID 改变，记录事件及影响，标为未满足本轮连续性标准。仅看累计帧数无法排除中途卡顿。采样窗口约 5 秒，控制年龄为采样值。精确停顿起止和网络切换时刻应结合打点与外部录制。

## 单独丢弃音频 Datagram

首次用局域网 IP 直连、标准画质和正常 Host 审批建立对照。设备 ID 模式下，直连 TCP 视频可以先于后台 ICE 被选中。当前 Host 会等待 Relay 备用视频发出首帧才在这一路径下启动后台探测。会话留在直连 TCP 时，从该会话的 TCP 结果无法判断 UDP 可达性。

使用 `-p:RelaxDeskAudioAcceptance=true` 构建单独的 Host 测试目录，按正常 Host 方式启动，保留原生 QUIC 和 Opus 库。默认标记是测试 Host 可执行文件同目录下的 `audio-acceptance-drop.marker`。也可在启动前设置 `RELAXDESK_ACCEPTANCE_AUDIO_DROP_FILE` 为尚不存在的绝对文件路径。只有此构建配置包含故障注入。它通过文件标记丢弃 Host 发出的音频 Datagram、心跳和音频恢复探测，其他 QUIC 数据及所有可靠流继续走原连接。Host 日志记录实际标记路径和 `audio_acceptance_drop active=1`，用于确认注入已经生效。

1. 在实际出现 `audio_first_write transport=QUIC-Datagram` 并稳定播放后记录 `switch-start`。
2. 创建标记文件并保留至少 20 秒。确认可靠音频已首写并持续播放；在测试结束或提前退出时删除标记。
3. 删除标记后继续等待最多 90 秒，观察是否有且仅有一次音频 Datagram 恢复首写，再观察至少 10 秒后记录 `switch-end`。另开一轮用 1 秒标记验证短暂丢包不会触发路径切换。
4. 保存报告并核对 `one_datagram_fallback_and_return`、会话 ID、视频/控制路径和连续性时限。该夹具验证音频独立回退与回升。使用路由器屏蔽整个 UDP 路径的测试另行验证共享网络故障。

Windows 回环可用 `dotnet <RelaxDesk.Smoke.dll> <Host.exe> --datagram-audio-host-drop-smoke` 预检同一夹具。Smoke 和测试 Host 都需可加载打包的 Opus 和 QUIC 原生库。

启动采集后可用 `python $collector drop-cycle --adb $adb --serial $device --run $run "build/$run.log" --drop-file $marker` 自动打标记并完成一次 20 秒丢包。该命令等待真实 Datagram 首写才开始，删除标记后最多等待 90 秒。采集结束后仍须用报告检查视频和控制连续性。

## 长时漂移与音画偏差

Android 记录的 `estimated_submit_skew_ms` 是同一 Host 时间线上的软件提交估计，正值表示音频源时间线在本机提交时领先。它可定位趋势，不能代表扬声器与屏幕之间的偏差。校正 ppm 是重采样器当前校正比例，设备时间戳观测为零时不可宣称验证了播放设备时钟。

使用同步素材，视频每 5 秒闪白一次、音频同时间发出短脉冲。可用 FFmpeg 生成有运动和持续低音背景的 60 秒文件，再在 Host 上循环播放。保持 HW 解码与循环方式固定，剔除文件循环接缝可能产生的额外间隙。用于评估时钟漂移的长测也可以把命令时长改为 3600，避免循环接缝。

```powershell
ffmpeg -f lavfi -i "testsrc2=size=640x360:rate=30" -f lavfi -i "aevalsrc=0.01*sin(2*PI*220*t)+0.5*sin(2*PI*1000*t)*lt(mod(t\,5)\,0.1):s=48000" -vf "drawbox=x=0:y=0:w=iw:h=ih:color=white:t=fill:enable='lt(mod(t,5),0.2)'" -ac 2 -c:v libx264 -preset fast -pix_fmt yuv420p -c:a aac -t 60 av-pulses.mp4
```

用带音轨的高速相机同步拍接收端屏幕和扬声器。把同一次录制中每个脉冲的首次亮帧和音频起点记入 `video_ms,audio_ms` CSV。记录相机帧率、音视频时间分辨率和设备距离。在开头、结尾和每次换网前后各取一组连续脉冲。CSV 的两列都以同一录制起点为零，配对错位或录制丢帧的片段排除，并保留原因。

```powershell
python $collector physical-av build/av-pulses-observed.csv
```

输出包含有符号音画偏差、绝对偏差的 P95 和首末偏差变化量。以稳态绝对偏差 P95 ≤ 80 ms、首末偏差变化绝对值 ≤ 20 ms 作为本轮建议阈值。报告中将软件提交估计、外部录制结果与采集装置精度分列。实机无录制时保留待测结论。

## 2026-12-06 真机基线

Samsung SM-X510，Android API 36，ARM64，ADB 仅报告 Wi-Fi 网络。使用仓库固定的 MsQuic、QuicTLS 和 libjuice 源码重新构建原生库，ARM64 APK 原生导出检查和设备端 ICE/QUIC 自检通过。原 Viewer 因签名差异不能原位升级，经授权卸载后安装新版。

经 USB ADB reverse 运行 75.07 秒的 Opus/TCP/TLS 对照。平板同一会话内提交增量为 1,499 个视频帧，收到 15 个匹配 Pong，取得 7 次设备时间戳观测。估算软件提交偏差中位数为 +20.1 ms，P95 为 +32.1 ms。首个采样窗口包含 3.74 秒视频帧间隔，超过连续性阈值。对照的合成采集速率不用于判断实际长时漂移。这一组数据也不能用于判断 Wi-Fi Datagram 或外部物理音画偏差。

同一平板通过设备 ID 的 TCP 对照按要求在 42 分 39 秒结束。Host 在约第 40 分钟记录直连 TCP 视频中断和控制流 EOF，报告包含多个会话关联 ID，未满足同一会话稳态标准。

随后使用局域网 IP 直连，平板首写确认系统音频为 Opus/QUIC Datagram，视频和控制均走 DirectQuic。首次注入未观察到音频回退，改用验收 Host 同目录的标记并核对 Host 丢包日志后，60.10 秒复测确认音频在注入 2.265 秒后回退到 TCP/TLS，在注入 49.805 秒后回到 Datagram。首次回升探测被丢弃，实际只发生一次回退和一次回升。期间同一会话收到 12 个匹配 Pong，视频和控制路径未变，视频提交增量为 1,074 帧。回升后出现一次 4.45 秒的视频提交间隔，未达到 1 秒连续性标准。Host 同期仍在编码，具体停顿原因待定位。此轮验证的是音频独立丢包，蜂窝换网和外部物理音画偏差未测。
