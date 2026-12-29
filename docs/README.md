# RelaxDesk 文档

[首次连接](../README.md#首次连接) · [安装与升级](guides/EXE-INSTALLERS.md) · [Android 使用指南](guides/ANDROID-VIEWER.md) · [连接故障排查](guides/DIAGNOSTICS.md) · [源码构建](guides/BUILD.md) · [验收](#验收)

## 核心总览

- [RelaxDesk 架构](ARCHITECTURE.md) — 进程边界、采集/编解码、传输通道与安全模型
- [路线与当前限制](ROADMAP.md) — 阶段目标、当前完成度与未完成项
- [性能指标与基准计划](BENCHMARKS.md) — 关键性能指标、对比基线与度量口径

## 安装与使用指南（`guides/`）

- **快速开始与安装**
  - [Windows 被控端快速开始](../packaging/roles/HOST.zh-CN.md) / [Windows 连接端快速开始](../packaging/roles/VIEWER.zh-CN.md)
  - [统一构建指南](guides/BUILD.md) — 开发运行、环境检查、测试、打包与依赖缓存
  - [Windows 安装、升级与卸载](guides/EXE-INSTALLERS.md) — 标准 RelaxPack EXE 安装包与便携包
  - [系统服务设置](guides/SERVICE-SETUP-UI.md) — HostShell 一键启用、修复与卸载系统服务
  - [Docker 部署中转服务器](guides/RELAY-DOCKER.md) — AMD64 / ARM64 镜像、版本固定、离线导入、Compose、授权与备份
  - [公网与异地访问](guides/REMOTE-ACCESS.md) — 虚拟组网、设备 ID 和 frp 配置
- **客户端与功能使用**
  - [Windows 连接端使用](guides/VIEWER-UI.md) — 连接管理、显示缩放、编码协商与统计面板
  - [Android 连接端](guides/ANDROID-VIEWER.md) — 构建、显示模式、触控、重连与排障
  - [键盘、输入法与鼠标](guides/INPUT.md) — 快捷键、本地 IME 提交与鼠标映射
  - [RGB 像素无损模式设置](guides/RGB-LOSSLESS-SETTINGS.md) — 无损与 4:4:4 模式选择及网络约束
  - [系统音频传输与播放](guides/SYSTEM-AUDIO.md) — WASAPI 混音输出、音量与播放路径
  - [虚拟显示器与隐私共享](guides/VIRTUAL-DISPLAY.md) — 虚拟屏配置与隐私屏幕说明
- **安全与排障**
  - [认证、设备信任与会话接管](guides/SESSION-ADMISSION.md) — 指纹核对、防爆破与单会话接管策略
  - [故障排查与日志](guides/DIAGNOSTICS.md) — 日志位置、诊断开关与常见连接问题排查

## 功能与架构设计（`design/`）

- **网络、互联与弱网**（建议先读总体架构，再按需查阅各增量专题）
  - [自适应连接架构](design/ADAPTIVE-CONNECTIVITY.md) — 多路径直连、目录候选与切换总体架构
  - [设备 ID、异地连接与 P2P/Relay 设计](design/P2P-RELAY-DESIGN.md) — 跨网段互联与低端设备性能主线
  - [访客 P2P 信令与首次直连](design/GUEST-P2P-SIGNALING.md) — 独立 WSS 信令与 QUIC 直连实现
  - [IPv6 直连、ICE 打洞与路径诊断](design/IPV6-ICE-DIAGNOSTICS.md) — Relay ID 会话的双栈偏好、候选筛选与路径诊断
  - [QUIC 视频中转与 WSS 回退](design/QUIC-MEDIA-RELAY.md) — 单端口 UDP 原样中转、配对与 WSS 回退设计
  - [连接路径优化实施设计](design/CONNECTION-PATH-OPTIMIZATION.md) — 并行直连发现、自动 TCP 重连与 QUIC 恢复
  - [自建 Relay 的 Viewer 准入与管理后台](design/RELAY-VIEWER-ACCESS.md) — 邀请码签发、管理后台构建与部署
  - [弱网快速恢复机制](design/WEAK-NETWORK-RECOVERY.md) — 停帧检测、QUIC 回退与快速恢复
- **画质、音频与优化**
  - [桌面文字画质与像素保真设计](design/TEXT-QUALITY-DESIGN.md) — 清晰度根因调查与像素保真方案
  - [HEVC Main10 4:2:0 HDR](design/HEVC-MAIN10-HDR.md) — HDR 协商、P010 PQ 色彩管线与 SDR 回退
  - [内置麦克风重定向](design/MICROPHONE-REDIRECTION.md) — 麦克风采集、传输与端到端设计
  - [连接、缓冲与 GPU 缩放](design/SHORT-OPTIMIZATIONS.md) — 连接错峰、缓冲池化与 D3D11 缩放复用
- **无人值守、会话与移动端**
  - [身份验证器与首次设备无人值守授权](design/TOTP-DEVICE-ADMISSION.md) — TOTP 动态码与设备信任
  - [无人值守与云服务器实现及验收](design/UNATTENDED-ACCESS.md) — 无人值守运行模式与云主机场景
  - [独立会话与 RDP 回环](design/INDEPENDENT-SESSIONS.md) — 已有 RDP 会话的附加与隔离
  - [嵌套虚拟机与远程桌面的文本输入兼容性](design/NESTED-VM-TEXT-INPUT.md) — Host 布局感知的扫描码、自动/手动策略与显式剪贴板补充（静态审查与修复任务见[修复记录](design/NESTED-VM-TEXT-INPUT-REVIEW.md)）
  - [Android 显示与触控](design/ANDROID-DISPLAY-INPUT.md) — 显示模式、缩放平移、触控板手势与快捷键盘
  - [Android 外接键鼠与触控板设计](design/ANDROID-EXTERNAL-INPUT-DESIGN.md) — 硬件键盘、鼠标与触控板事件映射
  - [Android 后台会话与上传调度](design/ANDROID-BACKGROUND-UPLOAD-QOS.md) — 后台会话、可恢复上传与传输调度

## 验收

已执行的项目只列「通过」或「未通过」。未执行、被阻塞或缺少必要证据的部分放在「未测试」中。各项结果限于所列场景，单项通过不能代替完整流程。

| 场景 | 验收清单 |
| --- | --- |
| 首次连接、桌面与输入 | [端到端验收](acceptance/PHYSICAL-ACCEPTANCE.md) · [光标和 DPI](acceptance/CURSOR-SYNC-VALIDATION.md) · [Windows 剪贴板](acceptance/CLIPBOARD-WINDOWS-ACCEPTANCE.md) · [嵌套虚拟机文本输入](acceptance/NESTED-VM-TEXT-INPUT.md) |
| Windows 权限与恢复 | [服务输入](acceptance/SERVICE-INPUT-VALIDATION.md) · [UAC 安全桌面](acceptance/UAC-DESKTOP-VALIDATION.md) · [MSTSC 断开恢复](acceptance/UNATTENDED-RDP-ACCEPTANCE.md) · [故障定位](acceptance/RDP-DISCONNECT-INVESTIGATION.md) |
| Android 文件传输 | [右键发送](acceptance/ANDROID-SEND-TO.md) · [复制下载](acceptance/ANDROID-CLIPBOARD-DOWNLOAD.md) · [目录浏览](acceptance/ANDROID-TRANSFER-BROWSER.md) · [后台上传](acceptance/ANDROID-BACKGROUND-UPLOAD.md) |
| Android 音频与输入 | [系统音频](acceptance/ANDROID-AUDIO-ACCEPTANCE.md) · [显示与触控验收](design/ANDROID-DISPLAY-INPUT.md#验收) |
| 网络、中转与调度 | [弱网传输](acceptance/NETLAB-QOS.md) · [自动画质与控制延迟](acceptance/NETLAB-ADAPTIVE.md) · [IPv6 与 QUIC 视频中转](acceptance/RELAY-QUIC-AND-ICE.md) · [ICE 双端排序实验](acceptance/ICE-FAMILY-EXPERIMENT.md) · [视频中转关联实验](acceptance/QUIC-RELAY-ASSOCIATION.md) · [原始 UDP 实验](acceptance/QUIC-RELAY-DATAGRAMS.md) |

## 性能与配置

- [中转服务器原生并发测试](BENCHMARKS.md#中转服务器原生并发测试) — 双架构分档压力、长稳测试、容量报告与复测命令
- [性能测试索引](../benchmarks/README.md) — 按场景选择复测方法
- [合成基准采集工具](benchmarks/BENCHMARK-COLLECTION.md) — 可复现的采集与探针命令
- [连接路径优化实测](benchmarks/CONNECTION-PATH-RESULTS.md) — 首帧对照、控制与视频路径、Android 设备验证和 P1 评估
- [低带宽与弱网性能测试指南](benchmarks/WEAK-NETWORK-TESTING.md) — 弱网拓扑与 MSTSC 办公室对照步骤
- [视频分片重放](benchmarks/VIDEO-IMPAIRMENT.md) — 确定性乱序、随机/连续丢包与断流重放
- [RelaxNetLab 实机视频实验](benchmarks/VIDEO-NETLAB.md) — 私有弱网网关实机视频采集与对比
- [视频长测与分组对照](benchmarks/VIDEO-SOAK.md) — 长时弱网视频对照、自适应乱序与预测帧双校验
- [MSTSC 功能对照](benchmarks/MSTSC-COMPARISON.md) — 与 MSTSC 能力对照及配置项评估
- [配置项盘点交互报告](reports/config-inventory.html) — 全仓配置项与默认策略交互式清单（数据文件：[config-inventory.data.js](reports/config-inventory.data.js)）
