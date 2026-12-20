# 连接、缓冲与 GPU 缩放

保持 RDM2 字节布局、认证、指纹、批准、设备绑定和原连接总预算。Phase 1 双 Windows Home 实机验收仍独立进行。

1. TCP 和固定指纹候选共用错峰调度，优先首个地址，再尝试另一地址族或同族备选。限制并发，失败立即补位，取消后释放未选中连接的资源。会话退出以首个异常或实际完成任务归因。合并小帧与元数据，借用缓冲到异步写结束。区分缩放与原尺寸的编码开销。
2. 池化 UDP 分片载荷和 TCP 小帧，保留跨队列完整帧的独立所有权。D3D11 编码器按纹理身份缓存输入视图，固定尺寸时复用缩放配置。队列有空间时唤醒采集，保留超时重检控制状态。空闲 DXGI 逐步延长等待，变化后复位。
3. 网络变更时停止过期候选工作，保留手工地址和已有中转回退。ICE 提名改为回调唤醒，释放时终止等待。抽离会话任务集合和退出归因，统一等待与回收。

验收包括同族阻塞和取消、逐字节回环及写入次数、队列唤醒、Release 原生和托管构建、已有自动化测试。短时合成对照记录分配和写入，硬件缩放需比较同场景原尺寸与缩放时的阶段耗时、尺寸及画面。

## 实现边界

- 普通直连和带指纹的 TLS 候选均按 DNS 顺序交错地址族，每个端点最多两个在途连接，首选未结束时等待 200 ms 再发起备选。失败立即补位。若两个连接都无响应，后续地址仍可能耗尽总预算。外层保留 4 个并发端点、最多 16 个候选和 900 ms 的预探测窗口。网络代次变化主动取消旧的目录查询与临时候选，手工配置地址继续参与。中转和 ICE 沿用原协商规则。
- 标准 TCP 写入合并最多 4096 字节，超出时优先合并帧头和元数据。UDP 发送按帧借用一块分片与帧头缓冲，异步发送结束后清零归还。大帧接收和跨队列数据保持精确长度与独立所有权。原画分块发送保持现有限时策略。
- 编码器私有 D3D11 Video Processor 只初始化一次缩放矩形和色彩配置，源纹理变化时替换输入视图。保留原有四张 NV12 表面和 MFT 释放跟踪。Host 区分 scaled 与 native_size 的 surface_setup 和 color_submit。提交时间不能表示 GPU 全部耗时。
- 满队列改为出队唤醒，最长 16 ms 后重检控制状态。普通 DXGI 等待从 16 ms 起，连续 8 和 24 次空读后分别改为 32 和 50 ms。收到画面或刷新后重置，保留静态细化策略。非画面事件在深度空闲时可能多等最多约 34 ms。
- SessionWorkers 为 12 个任务统一登记、观察、归因与回收。首个异常优先，正常退出使用实际完成任务名。ICE 每个 agent 一次提名，回调仅通知等待方，释放时结束等待。

## 短时验证

在仓库根目录执行。原生探针需普通交互桌面，缩放探针只在本地内存处理一张桌面，日志不包含画面。ICE 运行库路径需对应本机的 libjuice 构建。

~~~powershell
./scripts/build-native.ps1
dotnet build RelaxDesk.sln -c Release --no-restore
dotnet run --project src/RelaxDesk.Tests -c Release --no-build
$env:RELAXDESK_ICE_LIBRARY = (Resolve-Path build/ice-libjuice-windows/juice.dll).Path
dotnet run --project src/RelaxDesk.Tests -c Release --no-build -- --short-optimizations
./build/native/Release/RelaxDesk.NativeProbe.exe --capture-contracts
./build/native/Release/RelaxDesk.NativeProbe.exe --viewport-render-contracts
$hostExe = './src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.exe'
& $hostExe --codec-test hardware
& $hostExe --gpu-scale-probe
& $hostExe --dxgi-idle-sample 2 16
& $hostExe --dxgi-idle-sample 2 50
~~~

## 未测试

TLS 实际分包、网络吞吐、总进程分配和持续空读时的 CPU 负载。双机使用固定动态负载，比较原始尺寸与缩放后的像素质量、帧率、各阶段耗时、空闲后首次输入和切网恢复。
