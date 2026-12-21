# 视频长测与分组对照

基于 RelaxDesk d8c9f175、RelaxNetLab e290f1e，沿用 [N90 设备与构建步骤](VIDEO-NETLAB.md)。只给受限的配对测试夹具启用长测，现有网关 API、其他场景和默认产品行为不变。每次只运行一个 N90 实例。

```powershell
./scripts/netlab/video.ps1 -Peer $peer -Seconds 90 -Rate 5 -Event mixed -OutputDirectory artifacts/video-long
./scripts/netlab/video.ps1 -Peer $peer -Seconds 1200 -Rate 5 -Event mixed -OutputDirectory artifacts/video-long @mobile
python -B -m unittest discover -s scripts/netlab
```

超过 16 秒的测试在收到首帧后预热 10 秒，再计满指定秒数，上限 1200 秒。各层超时分别留出建连、报告、断开及清理时间。长测仍只采集私有回环包头统计，超过 300 秒时抓包容量从 8 MiB 提到 32 MiB，超限、丢记录或清理失败的结果作废。mixed 从第 200 个下行 UDP 包起，每 200 包丢掉相邻两包，间隔 100 包的中点推迟一包 37 ms。事件位置按包序确定，帧与包边界会变化。

呈现间隔及冻结统计包括测量窗口首尾间隙。窗口内每个提交的 relativeAge 使用本地提交时刻减去发送端编码前媒体时间戳，报告第 99 百分位减最小值。两钟不同步，该值只能反映额外延迟，含长期时钟漂移。decodeP99 是完整帧交给测试循环至 D3D11 Present 成功或 Android Surface 提交的第 99 百分位。均不代表物理输入到显示。帧数、FPS、延迟、冻结、修复后提交按测量窗口统计。链路字节、补帧请求、等待和修复计数包含预热，总流量还包含建连和收尾。
