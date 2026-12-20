# 系统服务与管理员窗口输入

| 验收项 | 结果 |
| --- | --- |
| 服务通道向普通窗口和管理员窗口发送鼠标、键盘事件 | 通过 |

## 未测试

Windows Home 和不同 Server 策略下的完整 Viewer 链路。在 Windows Home 与受影响 Server 上，通过真实 Viewer 执行：普通窗口 A → 管理员窗口 B → 任务栏 → 普通窗口 A；键盘、鼠标、拖动和断开后释放分别核对。可用 Viewer 的 `--elevated-key-probe`、`--elevated-mouse-probe` 创建显式提升的验收目标。

先在 Host 的服务设置中选择「更新/修复」，只升级应用会保留旧服务。分别验证[安全桌面](UAC-DESKTOP-VALIDATION.md)、锁屏登录和重启行为。

## 重复高权限窗口验收

先在目标机以管理员运行验收目标（60 秒自动退出），随后以普通用户启动驱动。将下面输出文件替换为尚不存在的绝对路径：

```powershell
HostUi/RelaxDesk.HostShell.exe --physical-input-elevated-target C:/Temp/relaxdesk-high-target.json
HostUi/RelaxDesk.HostShell.exe --physical-input-elevated-probe C:/Temp/relaxdesk-high-target.json C:/Temp/relaxdesk-high-result.json
```

驱动要求真实服务已更新，比较普通窗口及高权限窗口的事件计数。它只向专用目标发送点击、F8 与关闭专用目标的 F9，不是完整的 Viewer/LAN 验收。
