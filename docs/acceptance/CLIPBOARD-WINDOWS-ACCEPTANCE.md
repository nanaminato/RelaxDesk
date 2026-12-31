# Windows 剪贴板

| 验收项 | 结果 |
| --- | --- |
| Windows 会话首次写入时从 Viewer 复制文本并在 Host 粘贴 | 通过 |
| 本机 Windows 剪贴板与模拟对端通过命名管道双向按需收发截图，641×359 像素逐一比对 | 通过 |
| PNG、image/png、CF_DIB、带临时文件的截图、PNG 分配尾部填充、扩展位图头及无效 PNG 回退 | 通过 |

## 未测试

双向资源管理器粘贴、受保护目录、双机按需图片、真实剪贴板与 TLS 断流恢复、完整套件复测和性能对照。

## 双向截图粘贴

在两台 Windows 电脑上更新 Host 和 Viewer，连接并批准后再截图。分别用系统截图工具和常用的第三方截图程序复制一张带彩色标记的截图，在对端画图程序和聊天输入框中按 Ctrl+V。交换两端重复操作。核对图像尺寸、颜色和方向，确认收到的是图片，且没有同时发起临时文件传输。另从资源管理器复制一个图片文件，确认仍按文件粘贴。

首次粘贴前保持来源剪贴板不变。替换原图或断开会话后，未下载的旧图片应无法再从原会话拉取。

## Viewer 上的受保护目录

如果直接粘贴远端文件时资源管理器报告权限不足，在 Viewer 本地连接菜单选择「为受保护目录准备文件」。此操作把当前远端文件选择下载到 `%LOCALAPPDATA%\RelaxDesk\Clipboard`。传输校验成功后，Viewer 将剪贴板改为本地文件列表。在目标目录重新粘贴，根据 Windows 提示确认或提供管理员凭据。Viewer 以当前用户权限运行，受保护目录的写入和授权由本地资源管理器处理。

在开启 UAC 的 Windows 10/11 Home 上，用非提权 Viewer 连接 Host。从 Host 复制测试文件和一个含子目录的测试文件夹，选择上述菜单项，等待 Viewer 显示传输完成，再粘贴到需要管理员权限的测试目录。分别验证同意、取消和普通目录粘贴，核对复制结果及 SHA-256。下载期间在 Viewer 复制新文本，核实暂存结果不会覆盖新剪贴板。用完后可删除本次暂存目录。

## 双向按需文件粘贴

- 两端均支持此功能且会话授权文件剪贴板时，在任意一端用资源管理器复制文件或目录，只同步选择清单。接收端通过 OLE 提供 `FileGroupDescriptorW` 和 `FileContents`。枚举格式、读取清单、查询文件大小和打开流都不传输文件内容。
- 第一次读取某个文件的内容时，接收端通过已绑定的文件 TLS 通道拉取该文件。文件分块写入本地临时文件。OLE 流在请求范围收到后即可返回数据，包含文件末尾的读取等待长度和 SHA-256 验证。验证或传输失败会让读取报错。临时文件随流生命周期清理，会话取消时也会关闭已打开的临时文件。
- OLE 提供 `IDataObjectAsyncCapability`，允许支持该接口的粘贴目标在后台提取内容。实际是否异步由目标应用决定。
- Host 请求 Viewer 文件使用单独的一次性 TLS 绑定票据。两个方向都只能读取当前会话中对端主动复制的选择。与旧版本连接时使用原有的预传输流程。
- 诊断 `clipboard_paste_start` 和 `clipboard_paste_complete` 记录字节数和耗时，不记录路径。富剪贴板通道恢复过程中，Viewer 查询 Host 的备援清单也使用按需发布。Viewer 到 Host 的新清单等待富剪贴板通道恢复。
- 双向进度都在 Viewer 的独立窗口显示。粘贴触发文件内容请求时弹出，复制清单时没有窗口。显示当前文件、方向、进度、速度和预计剩余时间。窗口打开和鼠标点击取消时保持原窗口焦点。取消会结束当前文件传输，并清理接收方的未完成临时文件。

## 自动化入口

从仓库根目录运行。原生测试会改写当前交互式 Windows 剪贴板，必须在已登录的测试桌面执行；不加参数时如果剪贴板已有内容会以退出码 2 跳过。测试账号可加 `--replace-current-clipboard`；测试结束只恢复调用前的文本，若原来是图片或文件不会恢复。

```powershell
dotnet run --project src/RelaxDesk.Tests -- --clipboard-content
dotnet run --project src/RelaxDesk.Tests -- --clipboard-files
dotnet run --project src/RelaxDesk.Tests -- --clipboard-recovery-tls
dotnet run --project src/RelaxDesk.Smoke -- --file-clipboard-contracts clipboard-test-fixtures
dotnet run --project src/RelaxDesk.Smoke -- --clipboard-pull clipboard-test-fixtures
dotnet run --project src/RelaxDesk.Viewer -- --clipboard-paste-window
dotnet run --project src/RelaxDesk.Smoke -- --windows-file-clipboard --replace-current-clipboard
dotnet run --project src/RelaxDesk.Smoke -- --clipboard-image-contracts
dotnet run --project src/RelaxDesk.Smoke -- --delayed-image-clipboard-if-empty
```

`--windows-file-clipboard` 现在覆盖：

- 真实 Windows 剪贴板与本机模拟对端的双向图片通知、按需读取和像素校验；
- 写后序号等于当前序号（回归根因）；
- 本适配器写文本/HTML 后读回 `Echo=true`，不产生本地复制；
- 300 KB 文本、约 9 MiB PNG（超过旧 8 MiB 上限）和 8193 像素宽 PNG（超过旧 8192 像素边长上限）的写入、读回和像素校验；
- 自有 `CF_HDROP` 发布被识别为 `Echo`；
- 无标记的同路径 `CF_HDROP` 被抑制，不同路径的本地复制只报告一次，且会使旧文件发布失效；
- 重复读取同一文件列表序号稳定；
- 适配器销毁后远端文件列表失效；
- 真实适配器 + 同步器：远端写入不回传、真实本地复制只发送一次、旧修订不会覆盖更新的本地内容。

注意：>8 MiB 图片测试需要重新构建原生模块（`.\scripts\build-native.ps1`），否则旧 `RelaxDesk.Native.dll` 的 8 MiB/8192 边界会拒绝。

## Windows Home 双机操作清单

使用同版 Host 与 Viewer，以普通用户连接并批准。按下表在两个方向分别复测。

| 场景 | 操作及通过条件 |
| --- | --- |
| 单文件、多文件和目录 | 混选普通文件、零字节文件、嵌套目录、空目录及中文／日文名称，交叉测试 Ctrl+C/Ctrl+V 和右键。目标名称、空目录、文件数量和 SHA-256 一致。 |
| 快速与重复粘贴 | 复制后立即粘贴，再在两个不同目标目录重复粘贴。记录第一次是否缺失、是否粘贴了旧内容，以及第二次是否重新传输。 |
| 80 MiB 按需粘贴 | 两端各准备一个 80 MiB 文件，先按 Ctrl+C，等待 5 秒。记录对端“粘贴”变为可用的时间，并验证等待期间文件内容传输计数保持不变。对端按 Ctrl+V 后应开始传输，完成后比较长度和 SHA-256。交换源端与目标端，再用右键菜单重复。可用 `clipboard_paste_start` 和 `clipboard_paste_complete` 对照操作时间。 |
| 80 MiB 异步交互 | 两端分别限制带宽，让粘贴持续至少 20 秒。传输时切换资源管理器目录、选择其他文件，再操作远程桌面的普通窗口。记录 Explorer 和 Viewer 是否仍响应。对每个方向再执行一次中途取消并检查目标是否有残留。 |
| 交替复制和焦点 | 两边交替复制不同内容，Tab 或 Alt+Tab 切换、最小化后恢复 Viewer，检查两端顺序和目标文件。窗口恢复不应产生新的 `clipboard_rich_echo` 之外的上传/下载。 |
| 格式竞争 | 先复制文件，再复制文本、HTML、图片，再复制原来文件。检查旧文件没有覆盖较新的格式，连续复制同样的文本应合并。 |
| 目标剪贴板首次写入 | 在剪贴板尚未写入的 Windows 会话中启动 Host。连接后在 Viewer 复制文本，先在 Host 直接粘贴并核对内容。 |
| 连接后重新复制相同文本 | 建立连接前先在 Viewer 复制一段文本并使 Host 剪贴板内容不同。连接后确认 Host 内容保持原样，再在 Viewer 重新复制相同文本。Host 应能粘贴该文本。 |
| 传输中再次复制 | 开始粘贴大型目录，传输中复制另一份同名且内容不同的文件。记录旧传输是否完成或取消，任何完成的文件必须匹配对应源哈希；已开始的目录列表不应因新复制而失败。 |
| 大文件、取消和断网 | 传输多 GiB 文件，分别取消、断网和重连。核对无成功提示伴随错误哈希、无旧会话剪贴板引用、再次复制后可成功粘贴。 |
| 富通道单独断流 | 保持控制和文件 TLS 连接，仅关闭富剪贴板连接。临时阻断富通道重新附加，验证 Host 新复制的文件仍能在 Viewer 粘贴，同一清单只下载一次。放开附加后等待两端日志出现 `clipboard_rich_recovered`，双向验证文本、HTML 和 PNG，确认画面和控制会话未重连。再次中断并在附加前撤销权限，验证无法继续查询或建立新富通道。 |
| 大文本与图片 | 复制超过 2 MB 的文本和超过 8 MiB 的截图/照片，降低带宽让传输持续超过 10 秒，同时保持数据进展。两端粘贴后比较完整文本和图片尺寸/像素。 |
| 会话和服务 | 分别测试直接启动 Host 和通过服务协调进入普通交互会话。切换用户或锁屏后，验证剪贴板不会来自其他会话，并记录重新连接过程。 |
| 负载与可交互性 | 同配置分别采样空闲文件通道和双向大文件传输，每组至少 60 秒。记录两端 Host、Viewer CPU、私有内存峰值、网络吞吐、鼠标与键盘往返延迟以及卡顿，报告 p50/p95 和样本量。 |

在源目录与粘贴目标分别运行下面的 PowerShell。将输出保存到数据目录以外，排序后比较。目录条目包含空目录，文件条目包含长度和哈希。

```powershell
$root = (Resolve-Path -LiteralPath 'C:\ClipboardAcceptance').Path
Get-ChildItem -LiteralPath $root -Force -Recurse |
    ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($root, $_.FullName)
        if ($_.PSIsContainer) { "directory $relative" }
        else { "file $relative $($_.Length) $((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" }
    } | Sort-Object
```

## Windows 图片按需粘贴

在两端运行支持图片按需传输的 Windows 构建，使用一个已授权会话验证双向复制。建议用较大的自制图片，并在参与测试的机器上暂停会自动读取剪贴板的管理器或历史记录功能，便于区分应用读取与协议推送。

1. 在源机器复制图片，暂不在目标机器粘贴。从会话统计对比富剪贴板通道计数，复制后应只有通知级流量。
2. 在目标 Windows 应用中直接按 Ctrl+V，确认图片出现、尺寸和像素正确，且此时才增加图片传输量。分别使用会读取 PNG 和位图的应用。
3. 连续复制两张不同的图片，确认粘贴第二张。将源剪贴板换成文本或断开会话，确认未读取的旧图片不会被继续拉取。
4. 检查纯文本复制后仍可直接粘贴，文件仍按已有虚拟文件流程拉取。用旧版对端复测兼容路径。

核心套件的 `--clipboard-content` 包含大图通知与按需拉取的回环检查。Smoke 的 `--delayed-image-clipboard` 需要创建独立 Windows 窗口站的权限。也可在专用测试账户使用 `--delayed-image-clipboard-if-empty`，桌面剪贴板非空时该命令会跳过。
