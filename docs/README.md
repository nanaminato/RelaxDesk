# RelaxDesk 文档

文档面向当前实验版源码与相应安装包。不同版本的界面和功能可能不同；连接前请确认两端版本匹配。

## 安装与使用

- [Windows 被控端快速开始](../packaging/roles/HOST.zh-CN.md) / [Windows 连接端快速开始](../packaging/roles/VIEWER.zh-CN.md)
- [Windows 安装、升级与卸载](EXE-INSTALLERS.md)
- [Windows 连接端使用](VIEWER-UI.md)
- [Android 连接端](ANDROID-VIEWER.md) / [显示与触控改进及验收](ANDROID-DISPLAY-INPUT.md) / [Android 真机音频验收](ANDROID-AUDIO-ACCEPTANCE.md)
- [系统服务设置](SERVICE-SETUP-UI.md)
- [公网与异地访问](REMOTE-ACCESS.zh-CN.md)

## 功能与设计

- [架构](ARCHITECTURE.md) / [自适应连接架构](ADAPTIVE-CONNECTIVITY.md) / [路线与未完成项](ROADMAP.md)
- [设备 ID、异地连接与 P2P/Relay 设计](P2P-RELAY-DESIGN.md) / [弱网快速恢复机制](WEAK-NETWORK-RECOVERY.md)
- [桌面文字画质与像素保真设计](TEXT-QUALITY-DESIGN.md) / [RGB 像素无损模式设置](RGB-LOSSLESS-SETTINGS.md)
- [系统音频传输与播放](SYSTEM-AUDIO.md) / [内置麦克风重定向](MICROPHONE-REDIRECTION.md)
- [虚拟显示器与隐私共享](VIRTUAL-DISPLAY.md) / [多用户独立会话（RDP Loopback）](INDEPENDENT-SESSIONS.md)
- [身份验证器与无人值守授权设计](TOTP-DEVICE-ADMISSION.md) / [无人值守与云服务器实现及验收](UNATTENDED-ACCESS.md)

## 安全、验收与排障

- [认证、设备信任与会话接管](SESSION-ADMISSION.md)
- [无人值守与 MSTSC 断开验收](UNATTENDED-RDP-ACCEPTANCE.md) / [MSTSC 断开故障调查](RDP-DISCONNECT-INVESTIGATION.md)
- [键盘、输入法与鼠标](INPUT.md) / [远程鼠标样式同步验证](CURSOR-SYNC-VALIDATION.md)
- [Windows 双向文件剪贴板验收](CLIPBOARD-WINDOWS-ACCEPTANCE.md) / [UAC 安全桌面验收](UAC-DESKTOP-VALIDATION.md) / [服务输入验证](SERVICE-INPUT-VALIDATION.md)
- [故障排查与日志](DIAGNOSTICS.md)

## 性能与基准测试

- [近期实测与限制](../benchmarks/README.md)
- [性能指标与比较方法](BENCHMARKS.md)
- [采集工具](BENCHMARK-COLLECTION.md) / [弱网与 MSTSC 对照](WEAK-NETWORK-TESTING.md)
- [MSTSC 对照与配置面提升建议](MSTSC-COMPARISON.md) / [短时优化设计](SHORT-OPTIMIZATIONS.md)
- [物理环境测试清单](PHYSICAL-ACCEPTANCE.md)

旧开发日志、内部协议笔记、逐次修复和验收流水已从当前目录移除，原文可从 Git 历史追溯。自动化测试通过不等于目标硬件上的性能或部署验收通过。
