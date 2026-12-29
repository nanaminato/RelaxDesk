# 性能测试索引

按场景选择测试方法。验收结果只标记通过或未通过，未执行或证据不足的部分单列。原始采样保存在测试输出目录。

| 场景 | 复测方法 |
| --- | --- |
| 桌面、输入和实际显示 | [端到端验收](../docs/acceptance/PHYSICAL-ACCEPTANCE.md) |
| 编解码、传输、声音和资源 | [性能基准](../docs/BENCHMARKS.md) · [采集命令](../docs/benchmarks/BENCHMARK-COLLECTION.md) |
| 同条件办公对照 | [MSTSC 功能对照](../docs/benchmarks/MSTSC-COMPARISON.md) · [弱网测试](../docs/benchmarks/WEAK-NETWORK-TESTING.md) |
| 视频丢包、网关实验与长测 | [视频分片重放](../docs/benchmarks/VIDEO-IMPAIRMENT.md) · [实机视频实验](../docs/benchmarks/VIDEO-NETLAB.md) · [视频长测与分组对照](../docs/benchmarks/VIDEO-SOAK.md) |
| 文件传输与自动画质 | [网关测试](../docs/acceptance/NETLAB-QOS.md) · [控制延迟](../docs/acceptance/NETLAB-ADAPTIVE.md) |
| 中转服务器并发与长稳 | [中转服务器原生并发测试](../docs/BENCHMARKS.md#中转服务器原生并发测试) |

## 未测试

- **显示与输入**　持续 60 FPS、4K、双机 GPU 负载、物理输入到屏幕显示的延迟和同条件 MSTSC 对照。
- **编码与画质**　多 GPU 和不同驱动下的 HDR、码率控制与实际编解码协商。用相同内容和实际输出码率比较画质，补齐 4:4:4 尾延迟的配对样本，复测低端硬件的长时间桌面滚动。
- **无线网络**　测量链路容量和无线重传，区分 Wi-Fi、TCP 与接收调度对帧间隔的影响。
- **音频与移动端**　长时听感、采集与播放时钟漂移、物理音画同步及 Android 持续负载下的温升。
