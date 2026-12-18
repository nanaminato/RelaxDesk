# Windows 双向文件剪贴板验收

## 实际根因（本机真实剪贴板复现）

真实 Windows 剪贴板回归测试 `--windows-file-clipboard` 在修复前稳定失败于“发布文件列表”一步。根因不是版本排序算法本身，而是 Win32 剪贴板序号（`GetClipboardSequenceNumber`）的读取时机：

1. `EmptyClipboard` 和每次 `SetClipboardData` 都会改变序号，`CloseClipboard` 期间 Windows 还会合成派生格式并最终确定序号。
2. 适配器在 `CloseClipboard` 之前读取序号并把它记为 `writtenVersion` / `publishedFileVersion`，因此写完后真实序号已经继续前进。
3. 下一轮轮询看到“序号变化”，把本次远程写入误判为新的本地复制：
   - Viewer 会把刚下载并发布的远端文件重新当成本地复制上传；
   - Host 会把自己刚发布的 `CF_HDROP` 重新描述成文件提供；
   - 文件列表、文本和图片在两端来回覆盖，表现为“复制后粘贴不到”“旧内容覆盖新内容”或状态回环。
4. `7ffbaa2` 只调整了“已排队远端更新与新本地复制”的排序；它没有修正写后序号，也没有真实 Windows 测试覆盖。新增的原生测试默认在剪贴板非空时跳过，所以没有捕获这个失败。

此前修复后同一测试通过，并加入本机快照格式 `RelaxDesk.ClipboardSnapshot`。后续修复补上了剪贴板管理器重新发布内容但丢弃该标记的情况。

## 本次修复

- Windows 剪贴板从未写入时，序号可能为 `0`。适配器会尝试打开剪贴板并读取空快照，使接收端可以写入第一条同步内容。
- 建立会话时只记录已有内容。连接后重新复制初始快照中的文本时，即使内容完全相同也会同步一次。
- 所有写操作（文本、HTML、图片、`CF_HDROP` 文件列表）在 `CloseClipboard` 之后读取最终序号，再记录 `writtenVersion` 和发布版本。
- 每次写入附带本机专用快照标记；读取时返回 `ClipboardContentSnapshot.Echo`。同步器吸收 `Echo` 状态，不再把远程写入当成新的本地复制。
- 文件发布按规范化路径列表去重；连续观察到相同路径时复用选择。默认暂存目录中已接收的文件不会自动再次发送。连续复制相同路径会合并，复制其他内容后再选回原路径会重新发送。
- 文件发布基线跟踪内容变化，最终写入仍在 Win32 剪贴板锁内核对实际序号。系统只推进序号时可以继续传输，目标剪贴板换成不同内容时旧文件不会覆盖它。
- Viewer 本地文件选择丢弃已排队的冲突更新。文件通过独立通道发送，因此该事件不产生对端看不到的富剪贴板修订号。
- 富剪贴板从收到帧首字节起按读取进展计时，发送端按块写入。每次读写停滞 10 秒才超时。富通道发生 I/O 故障后，已授权的文件剪贴板可继续双向使用。Viewer 通过独立文件通道查询 Host 当前选择并下载，已处理的清单不会重复下载。查询只返回会话内的复制快照，清空或替换 Host 剪贴板后停止公布旧快照。两端更新后还会协商富通道自动恢复。Host 通过当前控制 TLS 通道发送短时一次性票据。Viewer 用原 Host 证书指纹建立新 TLS 并绑定，保留现有授权、剪贴板版本和工作线程。双方每空闲 5 秒发送心跳，连续 20 秒收不到帧首字节会触发恢复。重试间隔逐渐增加，最长间隔 15 秒。恢复后文本、图片及 HTML 继续同步；断流时已经开始发送的半帧可能需要重新复制。
- 会话结束时只清除本适配器发布且仍属于它的 `CF_HDROP`；后续替换成文本、HTML 或图片的剪贴板内容不会被误清空。
- `ClipboardFileSources` 保留最近 8 个快照，已开始的大目录粘贴/列目录不会因为 Host 又复制了别的内容而立即失效；会话结束统一 `Clear()`，不保留指向已结束会话的路径。
- Host 侧不再要求 `shellSessionId` 才创建文件来源；直接启动且位于交互式用户会话时也可提供文件剪贴板。
- 文本、HTML 和图片取消产品级大小上限：
  - 文本从 64 KiB、HTML 从 512 KiB、PNG 从 8 MiB 上限改为仅保留 `int` 可寻址和 PNG 字段的工程边界（最大 65535 像素边长，像素总量约 5.28 亿）。
  - 原生 WIC 编码/解码同步放宽；编码输出缓冲区按实际尺寸分配，不再固定 8 MiB。
  - 文本、HTML 和规范化后的 PNG 使用内容联判，标记丢失时仍可识别内容相同的回显。
- 新增诊断 `clipboard_rich_echo`（仅版本号）和原有 `clipboard_rich_collision`（本地版本 + 排队的远端修订号），不记录路径或剪贴板内容。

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

从仓库根目录运行。原生测试会改写当前交互式 Windows 剪贴板，必须在已登录的测试桌面执行；不加参数时如果剪贴板已有内容会以退出码 2 跳过（这是旧测试未真正执行的原因）。测试账号可加 `--replace-current-clipboard`；测试结束只恢复调用前的文本，若原来是图片或文件不会恢复。

```powershell
dotnet run --project src/RelaxDesk.Tests -- --clipboard-content
dotnet run --project src/RelaxDesk.Tests -- --clipboard-files
dotnet run --project src/RelaxDesk.Tests -- --clipboard-recovery-tls
dotnet run --project src/RelaxDesk.Smoke -- --file-clipboard-contracts clipboard-test-fixtures
dotnet run --project src/RelaxDesk.Smoke -- --clipboard-pull clipboard-test-fixtures
dotnet run --project src/RelaxDesk.Viewer -- --clipboard-paste-window
dotnet run --project src/RelaxDesk.Smoke -- --windows-file-clipboard --replace-current-clipboard
dotnet run --project src/RelaxDesk.Smoke -- --clipboard-image-contracts
```

`--windows-file-clipboard` 现在覆盖：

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

两台机器安装同一提交构建，使用普通用户登录，在真实 LAN 上连接并批准设备。每组同时测试 Host → Viewer 和 Viewer → Host。记录 OS 版本、连接类型、应用提交、复制和首次粘贴时间、失败时日志时间段，以及两端 `%LOCALAPPDATA%\RelaxDesk\logs` 中的 `clipboard_rich_*`、`file_transfer_*`、`channel_traffic` 记录。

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

## 当前验证状态

- 2026-12-10 在 `192.168.1.3` 部署剪贴板热修复并重启。目标使用关闭剪贴板重定向的远程桌面登录，Windows 剪贴板序号在登录后和测试文本框就绪时均为 `0`。新版 RelaxDesk Viewer 通过 LAN 复制一次文本，经 RelaxDesk 输入通道发送一次 Ctrl+V。目标文本框收到完整文本，粘贴时序号为 `6`。此验收覆盖重启后该 Windows 会话的首次粘贴。

- `--clipboard-pull` 验证 Windows Shell 格式枚举、虚拟文件描述符和原生 COM `IStream::Read`。双向各读取 80 MiB，要求首次读取前文件内容计数为零，读取后字节数和 SHA-256 匹配。该检查使用本机 TCP 回环与 OLE 数据对象，不会改写系统剪贴板。

- `--file-clipboard-contracts` 增加 80 MiB 单文件的双向 TCP 回环校验，分别比较内容字节计数和 SHA-256，并输出传输耗时。该检查使用剪贴板替身，覆盖现有暂存传输路径。Viewer 文件复制失败日志会保留 `rejection` 协议错误码，例如 `clipboard-changed` 或 `disk-full`，日志不含文件路径。

- 本次通过 118 项富剪贴板、37 项文件剪贴板核心契约、36 项 Windows 文件传输契约和 29 项 WIC 图片契约。
- 本次原生剪贴板测试无法在执行环境运行，Windows 返回 `thread-desktop-unsupported`。完整核心套件与独立 TLS 恢复用例在当前执行环境的会话证书准备阶段受阻。TCP 换连回归覆盖心跳、首次失败重试、双向内容恢复和撤权。真实 Explorer 双机验收和性能测试仍待在目标机器执行。


## Windows 图片按需粘贴

在两端运行支持图片按需传输的 Windows 构建，使用一个已授权会话验证双向复制。建议用较大的自制图片，并在参与测试的机器上暂停会自动读取剪贴板的管理器或历史记录功能，便于区分应用读取与协议推送。

1. 在源机器复制图片，暂不在目标机器粘贴。从会话统计对比富剪贴板通道计数，复制后应只有通知级流量。
2. 在目标 Windows 应用中直接按 Ctrl+V，确认图片出现、尺寸和像素正确，且此时才增加图片传输量。分别使用会读取 PNG 和位图的应用。
3. 连续复制两张不同的图片，确认粘贴第二张。将源剪贴板换成文本或断开会话，确认未读取的旧图片不会被继续拉取。
4. 检查纯文本复制后仍可直接粘贴，文件仍按已有虚拟文件流程拉取。用旧版对端复测兼容路径。

核心套件的 `--clipboard-content` 包含大图通知与按需拉取的回环检查。Smoke 的 `--delayed-image-clipboard` 需要创建独立 Windows 窗口站的权限。也可在专用测试账户使用 `--delayed-image-clipboard-if-empty`，桌面剪贴板非空时该命令会跳过。
