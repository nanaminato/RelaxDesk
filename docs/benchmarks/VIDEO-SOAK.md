# 视频长测与分组对照

基于 RelaxDesk d8c9f175、RelaxNetLab e290f1e，沿用 [N90 设备与构建步骤](VIDEO-NETLAB.md)。只给受限的配对测试夹具启用长测，现有网关 API、其他场景和默认产品行为不变。每次只运行一个 N90 实例。

```powershell
./scripts/netlab/video.ps1 -Peer $peer -Seconds 90 -Rate 5 -Event mixed -OutputDirectory artifacts/video-long
./scripts/netlab/video.ps1 -Peer $peer -Seconds 1200 -Rate 5 -Event mixed -OutputDirectory artifacts/video-long @mobile
python -B -m unittest discover -s scripts/netlab
```

超过 16 秒的测试在收到首帧后预热 10 秒，再计满指定秒数，上限 1200 秒。各层超时分别留出建连、报告、断开及清理时间。长测仍只采集私有回环包头统计，超过 300 秒时抓包容量从 8 MiB 提到 32 MiB，超限、丢记录或清理失败的结果作废。mixed 从第 200 个下行 UDP 包起，每 200 包丢掉相邻两包，间隔 100 包的中点推迟一包 37 ms。事件位置按包序确定，帧与包边界会变化。

呈现间隔及冻结统计包括测量窗口首尾间隙。窗口内每个提交的 relativeAge 使用本地提交时刻减去发送端编码前媒体时间戳，报告第 99 百分位减最小值。两钟不同步，该值只能反映额外延迟，含长期时钟漂移。decodeP99 是完整帧交给测试循环至 D3D11 Present 成功或 Android Surface 提交的第 99 百分位。均不代表物理输入到显示。帧数、FPS、延迟、冻结、修复后提交按测量窗口统计。链路字节、补帧请求、等待和修复计数包含预热，总流量还包含建连和收尾。

## PR 2 自适应乱序

夹具使用 `-Adaptive`，结果 window=-1。Windows Viewer 的本地实验使用 `RELAXDESK_VIDEO_REORDER_MS=auto`，不设置保持关闭。沿用单前驱、单缺片、时序、关键帧及代次检查。每条接收路径单独估计补齐所需时长，初始 7 ms。按成功等待时长的指数平均加 2 ms 余量，限 2–10 ms 且受接收侧剩余时间约束。连续失败两次收缩至 2 ms，四次后暂停一秒。只保留最近一次超时的帧号、缺片位置和时间，在 10 ms 内见到对应数据片才提前恢复。测试覆盖缺片不匹配、超时关闭、恢复、用户端上限和新的接收路径。实际 OS 调度可能超过名义上限。

## PR 4 相邻分片保护

`-PredictionRepair 6 -Striped` 在测试专用 test-clipboard-files 后端和双方都协商 video-prediction-stripe2-lab-v1 时生效，与旧的实验单校验互斥，依赖原关键帧保护。对选中的 4–16 片预测帧，RDF3 数据按序发送，两个 RDX3 校验使用 0/1 标识偶数片和奇数片，最后一片之后先发另一组校验。原关键帧和未保护帧不改格式。只用同帧数据，没有跨帧等待。校验按两包完整数据报同时扣费，最多积累三包额度。目标码率先减 3% 或 6%。预算和帧大小决定实际覆盖，不能保证修复任意两片。丢失两个同组片、长突发、校验不足时仍需原恢复流程。

`--datagram-repair` 验证 H.264/HEVC 奇偶组首尾、相邻两片、乱序和重复、同组多丢、未协商及超限保护。RepairedPairs 统计组帧时实际补齐两片的预测帧数。pairOutputs 在后续轮次按序号核对其提交数。

## 独立画质采样

`-Chart` 在合成视频顶部滚动 2 倍像素的黑色、红色、蓝色 3×5 数字，单独做最多 90 秒的质量对比。每秒最多采样一次 Windows 全尺寸 D3D11 背缓冲或 Android 测试 Surface 的 PixelCopy，不访问本机桌面。根据图中位置标记匹配参考，不假定异步拷贝对应最新提交。chartLuma 为数字带亮度 MAE，chartColor 为彩色字笔画的 RGB 通道 MAE，0–255 单位。未显示帧不计，采样数另列。画质采样会引入 GPU 读回和主机工作量，结果不可代替正常呈现性能。使用 `--video-chart-check` 校验 16 种位置和错误标识。`python scripts/netlab/video.py --minutes <log>` 可复核长测每个完整分钟的帧数、冻结和间隔。

### 排队保护

第一轮平板实验 P99 上升后，增加传输延迟保护。用本端组帧时刻减发送时间戳，维护允许每秒上移 2 ms 的相对低点。新到的后继帧若已比低点落后一个源帧间隔，不再等候缺片。未用完一帧时长时也只能使用剩余部分，并沿用更严格的原有时限。TransitVetoes 单独计数，零说明该轮没触发保护。

## 统计复核

用 `python -B scripts/netlab/compare_video.py baseline.log candidate.log` 输出逐对变化量，可追加更多成对路径。比较器拒绝设备、硬编状态、分辨率、源帧率、整形、注入、测量时长、预热、总目标或采样模式不匹配的日志。within3Pct 只表示双向载荷差不超过 3%，不是整体验收。所有变化为候选减基线，Pct 为相对百分比，Points 为百分点。peak100ms 为全程任意连续 100 ms 窗口内的双向载荷峰值，含建连与恢复。统计不含隧道或链路头。
