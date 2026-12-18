# RelaxDesk 文档导航

文档面向当前实验版源码与相应安装包。不同版本的界面和功能可能存在差异；连接前请确认两端版本匹配。

## 目录结构

| 目录 | 说明 |
| --- | --- |
| `docs/`（根目录） | 核心入口文档：文档导航、系统架构、路线图、基准计划与文档配图（`images/`） |
| `docs/guides/` | 安装部署、客户端使用、功能配置、安全说明与故障排查指南 |
| `docs/design/` | 架构演进、网络/传输、画质、音视频、无人值守与移动端功能设计 |
| `docs/acceptance/` | 物理环境验收清单、专项实机验证记录与故障调查 |
| `docs/benchmarks/` | 合成基准采集工具、弱网与 MSTSC 对照方法及配置面对比 |
| `docs/reports/` | 交互式配置项盘点报告（HTML/JS） |

---

## 核心总览

- [RelaxDesk 架构](ARCHITECTURE.md) — 进程边界、采集/编解码、传输通道与安全模型
- [路线与当前限制](ROADMAP.md) — 阶段目标、当前完成度与未完成项
- [性能指标与基准计划](BENCHMARKS.md) — 关键性能指标、对比基线与度量口径

---

## 安装与使用指南（`guides/`）

- **快速开始与安装**
  - [Windows 被控端快速开始](../packaging/roles/HOST.zh-CN.md) / [Windows 连接端快速开始](../packaging/roles/VIEWER.zh-CN.md)
  - [Windows 安装、升级与卸载](guides/EXE-INSTALLERS.md) — 标准 RelaxPack EXE 安装包与便携包
  - [系统服务设置](guides/SERVICE-SETUP-UI.md) — HostShell 一键启用、修复与卸载系统服务
  - [公网与异地访问](guides/REMOTE-ACCESS.zh-CN.md) — Tailscale / ZeroTier 与 frp（含 STCP）配置
- **客户端与功能使用**
  - [Windows 连接端使用](guides/VIEWER-UI.md) — 连接管理、显示缩放、编码协商与统计面板
  - [Android 连接端](guides/ANDROID-VIEWER.md) — 构建、显示模式、触控、重连与排障
  - [键盘、输入法与鼠标](guides/INPUT.md) — 快捷键、本地 IME 提交与鼠标映射
  - [RGB 像素无损模式设置](guides/RGB-LOSSLESS-SETTINGS.md) — 无损与 4:4:4 模式选择及网络约束
  - [系统音频传输与播放](guides/SYSTEM-AUDIO.md) — WASAPI 混音输出、音量与独立授权
  - [虚拟显示器与隐私共享](guides/VIRTUAL-DISPLAY.md) — 虚拟屏配置与隐私屏幕说明
- **安全与排障**
  - [认证、设备信任与会话接管](guides/SESSION-ADMISSION.md) — 指纹核对、防爆破与单会话接管策略
  - [故障排查与日志](guides/DIAGNOSTICS.md) — 日志位置、诊断开关与常见连接问题排查

---

## 功能与架构设计（`design/`）

- **网络、互联与弱网**
  - [自适应连接架构](design/ADAPTIVE-CONNECTIVITY.md) — 多路径直连、目录候选与切换架构
  - [设备 ID、异地连接与 P2P/Relay 设计](design/P2P-RELAY-DESIGN.md) — 跨网段互联与低端设备性能主线
  - [访客 P2P 信令与首次直连](design/GUEST-P2P-SIGNALING.md) — 独立 WSS 信令与 QUIC 直连实现
  - [自建 Relay 的 Viewer 准入与管理后台](design/RELAY-VIEWER-ACCESS.md) — 邀请码签发、管理后台构建与部署
  - [弱网快速恢复机制](design/WEAK-NETWORK-RECOVERY.md) — 停帧检测、QUIC 回退与快速恢复
- **画质、音频与优化**
  - [桌面文字画质与像素保真设计](design/TEXT-QUALITY-DESIGN.md) — 清晰度根因调查与像素保真方案
  - [内置麦克风重定向](design/MICROPHONE-REDIRECTION.md) — 麦克风采集、传输与端到端设计
  - [三批短时优化设计（2026-12-12）](design/SHORT-OPTIMIZATIONS.md) — 连接错峰、缓冲池化与 D3D11 缩放复用
- **无人值守、会话与移动端**
  - [身份验证器与首次设备无人值守授权](design/TOTP-DEVICE-ADMISSION.md) — TOTP 动态码设备准入提案
  - [无人值守与云服务器实现及验收](design/UNATTENDED-ACCESS.md) — 无人值守运行模式与云主机场景
  - [多用户独立会话（RDP Loopback）](design/INDEPENDENT-SESSIONS.md) — RDP Loopback 技术验证与边界
  - [Android 显示与触控改进](design/ANDROID-DISPLAY-INPUT.md) — 显示适配、触控板手势与真机验收
  - [Android 外接键盘、鼠标与触控板输入设计](design/ANDROID-EXTERNAL-INPUT-DESIGN.md) — USB OTG / 蓝牙键鼠、外接触控板与 DeX 输入架构提案

---

## 验收记录与故障调查（`acceptance/`）

- [目标设备物理环境测试清单](acceptance/PHYSICAL-ACCEPTANCE.md) — Windows Home 双机人工逐项验收清单
- [Windows 双向文件剪贴板验收](acceptance/CLIPBOARD-WINDOWS-ACCEPTANCE.md) — 按需虚拟文件粘贴与剪贴板恢复验证
- [远程鼠标动态样式同步验证](acceptance/CURSOR-SYNC-VALIDATION.md) — `PointerSync` 光标位图与 DPI 同步实机检查
- [UAC 安全桌面与 Server 任务栏验收](acceptance/UAC-DESKTOP-VALIDATION.md) — 高完整性窗口与安全桌面边界验证
- [服务输入修复与验证（2026-11-28）](acceptance/SERVICE-INPUT-VALIDATION.md) — Broker/SYSTEM 输入通道修复与实测记录
- [无人值守 MSTSC 断开：修复与验收记录](acceptance/UNATTENDED-RDP-ACCEPTANCE.md) — 断开恢复修复与 Server 验收状态
- [MSTSC 断开故障调查](acceptance/RDP-DISCONNECT-INVESTIGATION.md) — 断开会话导致采集/附加异常的根因分析
- [Android 真机音频验收](acceptance/ANDROID-AUDIO-ACCEPTANCE.md) — Android 真机音频播放与恢复验证

---

## 性能基准与报告（`benchmarks/`、`reports/`）

- [近期实测数据与限制](../benchmarks/README.md) — 实机/合成测量报告归档入口
- [合成基准采集工具](benchmarks/BENCHMARK-COLLECTION.md) — 可复现的采集与探针命令
- [低带宽与弱网性能测试指南](benchmarks/WEAK-NETWORK-TESTING.md) — 弱网拓扑与 MSTSC 办公室对照步骤
- [MSTSC 对照与配置面提升建议](benchmarks/MSTSC-COMPARISON.md) — 与 MSTSC 能力对照及配置项评估
- [配置项盘点交互报告](reports/config-inventory.html) — 全仓配置项与默认策略交互式清单（数据文件：[config-inventory.data.js](reports/config-inventory.data.js)）

---

> 旧开发日志、内部协议笔记、逐次修复和验收流水已从当前目录移除，原文可从 Git 历史追溯。自动化测试通过不等于目标硬件上的性能或部署验收通过。
