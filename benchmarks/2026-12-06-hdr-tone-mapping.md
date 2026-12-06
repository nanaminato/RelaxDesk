# HDR 转 SDR 曲线对照

2026-12-06，在 Windows 11 Home 26300 本机控制台验证。Intel Graphics 输出为 2560×1440，系统已启用 HDR。原生探针从 Windows Graphics Capture 成功取得 FP16 scRGB 帧，并转换为 BGRA8 SDR。采集报告显示 Windows SDR 参考白为 240 nit。物理采集只记录格式、尺寸和白点。

## 曲线与测量口径

Windows scRGB 将线性 1.0 定义为 80 nit。转换器先根据 Windows SDR 参考白进行归一化，再用色调曲线压缩高光，最后转成 8 位 sRGB。实验使用相同着色器，在 Direct3D WARP 上比较三个肩部起点。[Microsoft Advanced Color 与 scRGB](https://learn.microsoft.com/en-us/windows/win32/direct3darticles/high-dynamic-range) [SDR 参考白查询](https://learn.microsoft.com/en-us/windows/win32/api/wingdi/ns-wingdi-displayconfig_sdr_white_level)

| 肩部起点 | 18% 灰阶 | 50% 边缘 | 75% 边缘 | 参考白 | 白点以上可区分亮度级，80 / 160 / 240 nit |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 0.65 | 118 | 188 | 222 | 234 | 11 / 14 / 14 |
| 0.80（当前） | 118 | 188 | 225 | 243 | 7 / 8 / 9 |
| 0.95 | 118 | 188 | 225 | 252 | 2 / 2 / 3 |

前四列为 0–255 灰度码。亮度级从参考白以上每 20 nit 取样，最高 1000 nit，统计输出码值比上一采样更高的次数。边缘列使用归一化灰度近似文字抗锯齿半透明像素。三种曲线保持黑位，输出亮度随输入单调增加。

以当前本机 240 nit 参考白为例，0.95 比当前曲线提高白色码值 9，75% 的边缘码值一致，而白点以上可区分的亮度级从 9 减到 3。0.65 保留更多高光级差，也使普通白色和较亮边缘变暗。继续沿用 0.80。只有在真实文字和 HDR 视频负载下完成双机对照，才能判断独立预设的价值。

## 复现

```powershell
RelaxDesk.NativeProbe.exe --hdr-shoulder-probe
RelaxDesk.NativeProbe.exe --capture-contracts
RelaxDesk.NativeProbe.exe
```

最后一条需要已授权的本机物理控制台。WARP 灰阶结果不包含视频压缩、Viewer 显示器或人眼可辨性测量。
