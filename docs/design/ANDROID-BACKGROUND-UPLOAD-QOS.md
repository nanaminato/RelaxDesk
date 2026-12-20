# Android 后台会话、可恢复上传与传输调度

日期为 2026-12-20。基线为执行 `git fetch origin` 后一致的 HEAD 与 origin/main，均为 `e8c29ded452e29097ad82ab36faeb44229fe42c8`。相对 `314c6130` 有 15 个提交，涉及 127 个文件。沿用 Fluent 动效、手势和键盘、缩略图、HEVC 与编码回退、剪贴板文件限制及 Host 进度窗口。工作范围对应 Phase 2 可靠性和 Phase 4 移动端兼容性。

## 谁持有会话

进程内只允许一个活动远程桌面。相同主机、端口、用户和 Relay 路由重用现有对象，其他目标提示先返回当前会话。新建的 `SessionSlot` 按对象身份释放，迟到的清理不能释放下一个所有者。

| 对象 | 生命周期与退出条件 |
|---|---|
| RemoteSessionManager | 主线程取得所有权，持有应用 Context、启动参数、逻辑 SessionId 与独立 CTS。保留主会话的登录信息仅供已有重连流程使用。用户结束、超时、服务故障、Host 结束或恢复预算耗尽后释放 |
| SessionKeepAliveService | 持有匹配 SessionId 的管理器，提供会话与文件任务通知入口。仅由可见 Activity 的连接动作启动，NotSticky，进程退出后不自行登录 |
| RemoteDesktopSession | 每次建立物理连接推进一次 Generation。新的控制队列、媒体队列、按键集合、文件流及尝试 CTS。旧实例先完成清理再替换 |
| RemoteSessionActivity | OnStart 订阅并恢复尺寸、音量状态和画面。OnStop、OnDestroy 只解除本视图的事件、Surface 和输入绑定。重试截图仍通过 PixelCopy 获取 |
| FileTransferManager | 应用私有目录下的一份任务日志与单一工作循环。按已验证的 Host 证书与持久目录范围接入文件客户端。只取消当前发送尝试，用户指令另行落盘 |

`OnPause`、失焦、失去顶层窗口、桌面切换和断线沿用 AndroidInputRouter、KeyboardInputEngine、ModifierStateManager 及 ReleaseAllInputs。输入不进入任务日志。跨代不迁移旧输入队列。原有同一物理会话内的协商式控制流切换保持原有序号语义。

后台发送本会话的 `video-pause-v1` 并解除 Surface，保留控制心跳。Host 仅在该 Android SessionRunner 的主显示暂停时抑制音频帧。客户端保留用户静音偏好，并为旧 Host 本地静音。恢复时绑定 Surface、恢复订阅、重置解码队列到等待配置与关键帧的状态并请求关键帧。后台恢复以认证和通道就绪为准，不依赖屏幕实际出帧。

`AndroidDefaultNetworkWatch` 监听默认网络、地址和路由，按代隔离回调并更新已有直连缓存。NetworkChangeProbe 等待 500 ms 安静期后发专用 ping，4 秒内匹配 pong 则保留连接。普通心跳不覆盖探测序号。使用 ConnectionRecovery 的 1、2、4、8、8 秒退避及 ±20% 抖动，最多五次、总计 120 秒，新的默认网络可以提前唤醒等待。继续使用现有证书固定、设备密钥、密码、TOTP、Host 审批和路径偏好。恢复不自动同意接管，不在后台确认新证书。拒绝登录、证书变化、撤权或主动结束均不得作为普通网络故障持续重试。Windows 桌面锁定等过渡沿用原有有界恢复规则。

## Android 限制

现有服务使用 dataSync，承担用户发起的远程数据传输和文件上传。保留同一服务、同一超时预算。后台静音或暂停画面不能成为使用 mediaPlayback 的理由。未声明额外服务类型，未持有 WakeLock。长期仅心跳的交互会话没有单独的无限保活承诺，仍受系统节电、进程回收和时限约束。若将来拆分交互服务，需要按实际用途复核发行渠道要求。

Android 15 及以上针对目标 SDK 35+ 的后台 dataSync 有 24 小时内累计 6 小时的限制。OnTimeout 首先 StopSelf，再中断连接并记录超时暂停。若进程在异步写入前消失，下次启动仍将进行中的任务转为等待用户确认的暂停状态。Android 13+ 拒绝通知后，前台服务仍须提供通知，入口可能仅出现在系统任务管理器。应用主页始终保留文件任务入口。服务启动受限或前台提升失败会关闭本次连接并提示，避免失去服务托管后继续上传。

参考 Android 官方的[服务用途](https://developer.android.com/develop/background-work/services/fgs/service-types)、[超时及测试方法](https://developer.android.com/develop/background-work/services/fgs/timeout)和[通知权限](https://developer.android.com/develop/ui/views/notifications/notification-permission)。

## 通道与阻塞位置

选路以 `SessionClient.Attachments.cs`、`SessionClient.ReadSessionPaths()` 和 `FilePath` 为准。视频当前为 UDP 不能推出控制、文件也在 UDP 上。

| 路径 | 控制 | 文件、媒体与阻塞边界 |
|---|---|---|
| Direct，含 Tailscale 等可达地址 | 独立 TCP/TLS，协商后可走可靠 QUIC 流 | 文件使用 data-v2 票据绑定的独立 TLS 流，可选择 QUIC。TCP 单流有序阻塞，多个连接共享出口和无线链路 |
| P2P | 可由 Relay 控制迁移到已验证直连 TCP，或使用可靠 QUIC 控制流与备用 TLS | ICE/QUIC 可承载视频数据报及独立可靠业务流。文件可另选已验证的 TCP 直连或退回原传输。访客直连使用现有 GuestDirectTransport。不同可靠流仍共享连接拥塞窗口 |
| Relay | 目录授权后配对的 WSS 通道内使用端到端 TLS | 控制、文件、音频、视频按通道配对。每条 WSS 的 TCP 有序，服务器出口、转发预算、无线链路共享。允许视频、控制和文件分别迁移 |

Android 的 OutgoingControlQueue 容量 256，只有相邻可合并移动事件被合并。单写者分配实际 wire sequence。Host 的 _controlWrite、ControlFallbackChannel 和 DirectControlMigration 的写锁保护各自的写入和迁移。文件由 FileTransferClient._operation 独占有序流，Host 文件 worker 串行解析。文件窗口每四块及末块累计确认，最多 16 块，块上限 65536 字节。文件流故障可走一次 `file-recovery-v1` 的新票据绑定。旧服务端或第二次失败需重新接入授权会话。

## 任务与持久性

`Queued → Running → Completed` 为正常路径。短时中断进入 Waiting，已验证同一主机接入后继续。用户暂停进入 Paused，网络事件无法解除。取消先写 Cancelling，再中断当前发送或等待重新联网发送取消；已确认取消进入 Cancelled。已提交与取消相撞时，以 Host 的 committed 回执为准。源、权限或磁盘问题进入 Failed 或 Paused，由用户处置。主动离开桌面可以继续、暂停或取消上传，选择继续时保留授权连接，最后一个活动任务结束后退出。

私有 `NoBackupFilesDir/uploads/uploads.json` 使用临时写、Flush 和替换。最多 64 个任务，记载随机 ID、源 URI、目标名、大小、SHA-256、Host 范围、恢复凭据、最近收到的累计进度、状态和原因。只在初始身份就绪、指令、状态转换及周期采样时更新。崩溃时进度可以落后于 Host，永远不以本地数值跳过文件字节。恢复凭据与 URI 属敏感数据，不写诊断日志，不随系统备份。日志在应用私有目录中未再单独加密。

SAF 申请持久只读授权。可定位的完整文件沿用 ParcelFileDescriptor 快速路径，持有描述符直至流关闭。其他来源在私有目录中按 64 KiB 复制，每 4 MiB 检查至少 128 MiB 的安全余量。复制结束后替换为任务专属快照，清除失败的临时副本，终态释放暂存和不再引用的 URI 授权。临时授权在尚未完成快照前丢失时需重新选取。发送前计算 SHA-256，重启、用户恢复和换流时复核，轮转复用同一任务的哈希。最终必须由 Host 验证完整内容。

## 线协议与安全边界

会话请求和确认协商 `durable-upload-v1`，须有设备签名证明、文件授权、受控目录和 FileResume。持久目录范围由 Windows 根目录对象身份派生，目录更换后不自动重放。新能力只开放单个直接文件名，不开放剪贴板暂存区的任意读取。二进制 chunk 保持 v2 布局，旧桌面端的进程内恢复、轮换票据和剪贴板限制保持独立。缺少新标志时 Android 提示旧 Host 只能重新上传，持久任务不会悄悄降级。

| 帧 | 处理 |
|---|---|
| upload-open | Id 是跨连接不变的 32 位十六进制 GUID，ResumeToken 是客户端在首次发送前持久化的 256 位随机值。Path、Length、Hash 必须与原任务相同。ready 返回 Host 偏移、全文件哈希、凭据及完成标志 |
| chunk / progress | 校验序号、请求 ID、偏移、长度和权限。先将临时文件刷盘，再替换检查点，最后发送累计确认。丢 ACK 后重开时截断检查点以外的数据 |
| suspend | 到完整帧边界停止，排空在途 ACK。Host 刷盘并保留文件，返回暂停位置。下一任务可以使用同一加密流 |
| upload-status / upload-cancel | 只在文件流空闲时按设备身份、当前根目录、任务 ID 与凭据查询或取消。取消保存终态，重复取消安全。已提交时返回 committed，不能删除最终文件 |
| complete / result | Host 比对初始指纹、完整长度和实际 SHA-256。恢复过的文件重新读取完整内容，确认授权后同目录移动。写入 committed 回执后才答复。丢失结果时重复 open 不重复写入 |

Host 在当前用户 LocalApplicationData/RelaxDesk/UploadJournal 下按目录身份分区，以已验证设备和任务 ID 的摘要索引，只存恢复凭据摘要。每任务独占文件锁，状态文件以临时文件刷盘替换。部分文件在目标目录中，重新打开前核对目录、文件标识、链接数、重解析点和最终路径。提交前写 committing，若崩溃发生在移动与回执之间，通过原临时文件身份和长度确认移动结果。同名冲突沿用 Host 决策窗口，重命名记录实际目标，覆盖在重开时需再次允许。没有窗口时拒绝冲突。保留上限按目录检查 64 个未完成任务和 64 GiB 声明长度，单文件上限 50 GiB。新建任务时尝试清理七天前记录。过期清理、文件系统写缓存和异常断电不等于数据库级事务保证。

## 调度和观测

每条物理连接使用自己的 BandwidthCoordinator。控制、媒体、文件分别保留 256、32、32 个待调度位置。优先级决定下一个完整帧的写入准入，独立流不会为正在等待网络完成的文件写持有公共锁。QUIC 继续使用控制 65535、Opus 32768、文件 0 的原生流优先级。同一文件流不能在帧中插入取消；用户暂停或取消当前操作时先中断读取并在完整帧边界排空。多任务按最多约 8 MiB 或 8 秒轮转，离线取消待发送时提前让出。旧 Host 按整个文件串行。

初始上限为 512 KiB/s，默认最大 20 MiB/s。令牌按单调时钟补充，突发量取一帧和当前状态的时间预算中较大者。前台允许 10 ms，后台允许 25 ms。前台和后台块大小约对应 10 ms 和 25 ms 预算，限定 1 到 64 KiB。每约 0.5 秒依据累计确认的上行量和收到的视频量分别估计，使用当前采样和上次估计的 90% 中较高者。估计表示近期有效负载，不能直接读作接入链路标称容量。Android 保守地按共享介质处理，前台为下行预留最多三分之一预算，Relay 的扣减比直连更大。

控制深度超过 3 或排队超过 8 ms 时立即请求减速。RTT 连续两次高于最小值 20 ms（后台 60 ms）也会触发减速。只更新队列的事件不计作 RTT 样本。每 300 ms 最多一次降至原速的三分之二。健康且利用率达到 70% 时，前台降速后的 3 秒内每次尝试增长 10%，其余前台时间增长 50%，后台增长 100%，每次最少增加 4 KiB/s。明显低利用率时调整到确认速率的 1.25 倍，最小 16 KiB/s。日志 RelaxDeskContinuity 的 qos 含上下行估计、文件有效速率、预算、RTT、控制排队时间、队列深度和恢复偏移。另记 file_path、connection_generation 和 reconnects。只在启用诊断时输出。

## Windows 发送端的 QUIC 实验选项

Host 进程启动前显式设置 `RELAXDESK_QUIC_VIDEO_CC=bbr` 可在创建 MsQuic 服务端配置时选择 BBR。这个选项作用于共享该 QUIC 连接的所有下行流，包括文件下载、控制响应和视频。客户端上传方向保持运行库默认设置。运行库拒绝可选算法并返回不支持或参数错误时，使用同一套证书与传输参数重试默认配置。其他错误沿用原有失败路径。当前头文件仍将 BBR 标记为预览功能，默认不启用。没有改变线协议、发送队列上限或旧端能力协商。

加密数据包丢失、分片损坏与发送积压需分别观察。用 64 KiB H.264 标记的随机负载保持请求节奏，交叉比较是否使用已协商的 XOR 修复和实际生效的拥塞控制算法。只对收到且内容正确的帧计算延迟，同时报告交付分母、写入耗时和接收队列丢弃。参考 [RelaxNetLab 弱网复测](../acceptance/NETLAB-QOS.md)。

[运行命令、测量数据、未验收项及真机复测步骤](../acceptance/ANDROID-BACKGROUND-UPLOAD.md)
