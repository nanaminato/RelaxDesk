# 嵌套虚拟机与远程桌面的文本输入兼容性设计

| 项目 | 内容 |
| --- | --- |
| 状态 | 已实现（核心协议、Windows 规划器/分类器、Host/Worker、Android 与 Windows Viewer 及自动化契约已完成；真机/实体虚拟机验收矩阵待执行） |
| 基线 | main / e633ee443827f77b6e29713c62a1e9d0593cffaa（2026-12-24） |
| 范围 | Android / Windows Viewer → Windows Host → VM 或嵌套远程桌面 |
| 关联 | [键盘与输入法](../guides/INPUT.md)、[Android 外接输入](ANDROID-EXTERNAL-INPUT-DESIGN.md)、[服务输入验收](../acceptance/SERVICE-INPUT-VALIDATION.md)、[剪贴板验收](../acceptance/CLIPBOARD-WINDOWS-ACCEPTANCE.md) |

## 1. 问题与目标

用户可通过 Android 远程操作 Windows 宿主机，但在宿主机打开的虚拟机控制台内，手机输入法提交的文本似乎无法输入。普通应用正常、物理键或功能键正常而软键盘文本失败时，应优先调查 Windows 文本注入与虚拟机键盘转发的差异。尚无该用户现场的虚拟机型号、布局、权限、输入法及事件样本，因此以下是基于代码的高可信根因假设，不是每种虚拟化软件均已复现的结论。

目标是尽可能让英语、数字、常见符号和多字符提交以模拟物理键的方式进入嵌套目标，同时保留默认 Unicode 输入的中日文、符号、Emoji 和普通 Windows 应用体验。自动判断适用场景，提供手动覆盖与显式剪贴板操作。无需虚拟机 Guest Agent、内核键盘驱动、额外监听端口或第三方输入框架。不对真正的硬件 HID 事件、Raw Input 应用或任意来宾字符布局作保证，也不绕过既有权限、焦点、授权与安全桌面边界。

## 2. 基线代码及根因

| 层 | 已有实现与应复用部分 |
| --- | --- |
| IME 桥接 | [RemoteSessionActivity.Keyboard.cs](../../src/RelaxDesk.Android/RemoteSessionActivity.Keyboard.cs) 的 BuildKeyboardIme 将 commit、composing、finish、delete、key 回调交给 [AndroidInputRouter](../../src/RelaxDesk.Android/Input/AndroidInputRouter.cs)；[RemoteImeEditText](../../src/RelaxDesk.Android/RemoteImeEditText.cs) 负责 InputConnection。 |
| Android 状态层 | [KeyboardInputEngine](../../src/RelaxDesk.Android.Media/Input/KeyboardInputEngine.cs) 的 HandleImeCommitText 先处理去重、快捷键和 UI 修饰键；ScancodePreferred 只将单个可映射字符转为键事件，其余走 BuildUnicodeChunks（512 UTF-16 单元的客户端分块）。中间候选不应重复发往远端。 |
| 已有模式 | [KeyboardInputMode](../../src/RelaxDesk.Android.Media/Input/KeyboardInputMode.cs) 已有 Auto、ScancodePreferred、TextInput；[CharacterKeyMapper](../../src/RelaxDesk.Android.Media/Input/CharacterKeyMapper.cs) 使用固定 Set-1 映射，普通符号受限。即使英文字母也可能因 AZERTY/Dvorak 等来宾布局不匹配而错误。 |
| 已有 UI | [RemoteSessionActivity.Menu.cs](../../src/RelaxDesk.Android/RemoteSessionActivity.Menu.cs) 已有输入模式入口；[ExternalInputPreferences](../../src/RelaxDesk.Android/Storage/ExternalInputPreferences.cs) 保存模式整数 0/1/2 和旧配置迁移；[AndroidInputRouter](../../src/RelaxDesk.Android/Input/AndroidInputRouter.cs) 变更模式前 ReleaseAll。无需新增重复菜单或改变既有枚举值。 |
| 传输 | [RemoteInput / InputProtocol](../../src/RelaxDesk.Core/Input/RemoteInput.cs) 定义 input-v2 的 key / text / release 等；text 限 1024 UTF-16 单元、拒绝 NUL/非法代理项等。 [RemoteDesktopSession](../../src/RelaxDesk.Android/Networking/RemoteDesktopSession.cs) 发送有序 input-v2，使用已有按键所有权和显示代次。 |
| Host | [VideoHostSession.Control.cs](../../src/RelaxDesk.Host/Media/VideoHostSession.Control.cs) 的 HandleInputPacketAsync 通过 AccessGate、显示切换屏障及暂停检查，使用普通输入会话或转发到提升权限的 worker。不能在此处按进程名直接另行调用 SendInput。 |
| Windows 注入 | [WindowsInputSession.cs](../../src/RelaxDesk.Windows/Input/WindowsInputSession.cs) 的 WindowsInputPlan.BuildKey 在有 scan 时使用 KEYEVENTF_SCANCODE；Build 的 text 分支将每个 UTF-16 单元生成 flags=4/6 的 Unicode down/up。没有前台窗口分类或动态字符→扫描码规划。WindowsInputSession 已有串行、接受前缀记录、部分注入失败清理和 deferred release。 |
| 提升输入 | [ElevatedInputWorker](../../src/RelaxDesk.Windows/Input/ElevatedInputWorker.cs)、[ServiceDesktopWorker](../../src/RelaxDesk.Windows/Input/ServiceDesktopWorker.cs) 均使用 WindowsInputSession；[AdminInputChannel](../../src/RelaxDesk.Core/Input/AdminInputChannel.cs) 和 [AdminInputConnection](../../src/RelaxDesk.Session/AdminInput/AdminInputConnection.cs) 负责已授权 IPC。必须在实际执行注入的交互桌面读取布局。 |
| 桌面端 | [ViewerWindow.TextInput.cs](../../src/RelaxDesk.Viewer/Input/ViewerWindow.TextInput.cs) 同样 SendRich(text)。因此 Host 统一方案也应惠及 Windows Viewer。 |

Unicode 路径由 Windows 合成 VK_PACKET，经目标应用消息处理得到字符；虚拟机控制台可能只转发可识别的键事件而忽略这种消息。扫描码路径表达的是模拟键的位置而非 Unicode 字符，通常更适合被此类控制台转发，但来宾自己的键盘布局、锁定键、输入法和捕获状态决定最终字符。SendInput 返回成功只表示事件进入宿主机输入流，不能证明目标应用或来宾已接收并显示文本，更不能据此自动重试。

短期排障：当前版本可在 Android 会话菜单选择「扫描码优先」，使用英文输入法试打单字符，以及用附加键盘测试功能键；这是绕行而非完整修复。

## 3. 用户体验及策略

复用现有输入模式入口，统一 Android 和 Windows Viewer 的文字提交含义（Windows Viewer 可在现有文字提交或会话菜单中选择）：

| 模式 | 新 Host 行为 |
| --- | --- |
| 自动（默认） | 普通窗口、不能可靠识别的窗口：Unicode；确认是已验证的 VM/嵌套远程桌面控制台且文本可无歧义映射：扫描码；否则 Unicode 并在兼容目标中提示可能需要粘贴，不自动写剪贴板。 |
| 扫描码优先（兼容模式） | 对新收到的已提交文本按当前布局进行扫描码规划，无需自动识别成功。不可安全映射时整条 text 消息回退 Unicode（不混合注入），提供清晰提示；需要任意字符时用户可显式选择剪贴板。 |
| 文本输入 | 强制现有 Unicode 路径，任何目标窗口均不自动转换。 |
| 发送文字到剪贴板 / 粘贴 | 单独的显式操作，不是第四个持续输入模式；参见第 7 节。 |

- 物理键、功能键、鼠标、既有快捷键及修饰键组合维持当前 input-v2 key/button 等语义，不把它们改成文字。text 只表示经 IME 确认的内容。
- 可在已打开的键盘工具栏轻量提供现有模式菜单的快捷入口；不要复制选项页。支持已有语言资源的翻译与可访问性；旧 Host 的显示应明确为「扫描码优先（旧版，仅部分字符）」。新 Host 的兼容提示只在状态变化或用户请求时出现，不为每字符弹 Toast。
- 模式可按设备保存（建议沿用原全局值作为新设备初始值，不覆盖其他连接；旧枚举值和迁移保留）。会话内更改需先结束/清除本地 composing、释放本方拥有的修饰键并重置去重状态，之后的新提交采用新模式。旧消息不重新解释。
- 第一阶段不自动启用未验收的目标类别；提供 Host 侧关停自动判断的诊断/策略开关（默认按上述策略，发现回归可关）。安全桌面、登录前、未知或切换中的桌面一律保留原注入策略或拒绝，禁止兼容 clipboard 操作。

## 4. 架构与协议

### 4.1 重点：在 Host 端解析目标布局

```mermaid
flowchart TD
    I[IME 已提交文字 / Windows 文字提交] --> P[input-v2 text + 可选策略]
    K[实体键 / 功能键 / 快捷键] --> A[已有有序输入与授权屏障]
    P --> A
    A --> W[实际执行注入的 WindowsInputSession]
    W --> T{仅 text：策略、桌面、前台目标}
    T -->|普通 / 强制文本| U[现有 Unicode plan]
    T -->|兼容目标| M[Host 键盘布局映射与验证]
    M -->|完整可映射| S[扫描码 plan]
    M -->|不可映射，尚未发送| U
    U --> N[现有 Apply / Record / Release]
    S --> N
    W -->|非 text| N
```

建议新增纯规划器（名称可调整）TextInjectionPlanner，与 WindowsInputPlan 同层，输入为 validated text、策略、不可变目标上下文、修饰键/锁定状态和可替换的 IKeyboardLayoutMapper；输出 Unicode / Scancode / Unavailable、NativeInput 序列及不含文本的原因码。WindowsInputPlan 的 Unicode 基线与 key 快路径保持原状，调用点在 WindowsInputSession.Inject 的 text 分支。Win32 上下文采集集中于 Windows 平台层，不进入 Core、移动端或网络线程的 UI。

不要在 Host 管理 UI、Session 0 或 Viewer 侧猜实际键盘布局；提升权限的路径也要在其原有专用 input desktop thread 中解析同一策略。若 Host 当前不是实际执行注入的进程，不做两次规划。既有服务和普通进程共享实现，不新增特权。

### 4.2 协议兼容（建议扩展，实施前以现有握手契约复核）

现有 Android Auto 和 TextInput 都可能提交相同的 text 消息；Host 无法仅凭 kind 区分用户明确选择 Unicode 还是允许自动判断。不得无条件更改旧客户端收到的 text 含义。

- 在当前 hello/approved 的 Capabilities 机制（参见 [VideoHostSession.Handshake.cs](../../src/RelaxDesk.Host/Media/VideoHostSession.Handshake.cs)、[SessionClient.Connect.cs](../../src/RelaxDesk.Core/Connection/SessionClient.Connect.cs)）协商可选 text-injection-policy-v1。它是功能协商，不是媒体 codec，也不是新增 clipboard 或 input 授权。未双方确认不得发送扩展字段。
- 建议 RemoteInput 增加仅 text 允许、空值省略序列化的 TextMode 字段：auto / scancode-preferred / unicode。沿用 input-v2、已有 sequence、DisplayGeneration、DisplayId、大小上限、传输队列及控制路径；不新增每个字符的网络往返。拒绝未知值、非 text 携带模式、未协商携带模式或重复字段等非法包。保留 ToString 日志脱敏。更新 InputProtocol、AccessGate、Wire 的严格契约与测试，检查握手端、direct/relay/TCP/QUIC 回退及向 worker 的 IPC 严格验证；不放宽无关字段。
- 新客户端连接新 Host：已提交的普通文本由 IME engine 输出带策略的 text，而非将普通字符提前按固定 US 表转换；ScancodePreferred 中 IME SendKeyEvent 的可打印普通字符也应统一提交语义并去重。物理键、特殊键、IME 删除、明确的 Ctrl/Alt/Win 快捷键仍按 key 处理。保持原本 composing 真正提交、长文本分块和代理项不切断的规则；禁止把候选更新逐字发出。
- 新客户端连接旧 Host：Auto/TextInput 保持旧 Unicode；ScancodePreferred 保留现有本地单字符及 KeyEvent 行为；不发送 TextMode。旧客户端连接新 Host：缺字段继续使用原 Unicode 或显式 key，避免猜测用户意图。这样默认自动能力要求两端更新；无需重新设计移动端 IME。
- Host 运行中的模式与能力限于当前已认证会话；同步传递经验证的 text 策略给普通/提升 worker。IPC 不接受 Viewer 任意指定目标进程、线程或桌面。若 worker 或服务版本不匹配而不能安全支持该能力，握手不得宣告支持。重连重新协商；控制迁移仍保持有序且不得重放已经执行的输入。
- 对兼容目标不可映射或环境变化，建议在协商能力内提供有界、非阻塞、按输入序列关联的状态通知（例如 text-injection-status-v1，枚举 scanned / unicode-fallback / unavailable；成功无需逐字符 ACK），不得把字符、文本、标题、完整进程路径发回客户端。错误/状态包严格校验、限速，并区分注入计划、部分发送和目标已收到（最后一项不可观测）。不能为等待状态阻塞键鼠、视频或 clipboard。

## 5. 自动分类和动态布局

### 5.1 前台快照及保守分类

在现有桌面、授权、显示屏障通过后，且准备注入时才查询前台 HWND、根/owner HWND、窗口线程和 PID（GetForegroundWindow / GetWindowThreadProcessId / GetAncestor，必要时 GetGUIThreadInfo）。使用有限的进程 basename + 窗口类 + 控制台特征规则表，记录为何匹配；不可用、进程退出、窗口切换、非控制台对话框/设置窗口和未知应用皆不自动切换。不要凭通用标题包含 VM、Remote 等字符串匹配，不读取窗口正文，不依赖网络进程列表，不自动拉起或激活窗口。

首批候选：VMware Workstation/Player、VirtualBox 的 VM console（VirtualBoxVM）、Hyper-V VMConnect；后续根据真实采集加入 mstsc 等嵌套远程桌面及其他控制台。名称仅为候选类别，真实 exe / class / capture 特征必须由 M0 样本确认；不要未经测试直接把所有同进程窗口都列为可信控制台。自动匹配失败时手动模式仍可用。可缓存经过验证的静态类别映射，但每次提交必须重新确认 HWND、PID/TID、当前 HKL、桌面/epoch 与焦点；避免因同名进程或窗口句柄复用得到陈旧结果。使用有界 API，失败即保守回退；鼠标和普通物理按键路径不新增探测。

### 5.2 字符到扫描码

1. 对普通兼容 text，取得真实前台线程的 GetKeyboardLayout(tid)；它只说明宿主机布局，不能读取来宾布局。假设宿主机与来宾使用相同布局/按键位置；提示用户设置匹配。若明确不同，在下一阶段允许每设备选择受控、已安装且已测试的目标布局覆盖；默认不加载/激活全局布局，也不猜。
2. 在同一快照下规划整个已验证 text 消息。使用 VkKeyScanExW 寻找单个字符的 VK 和 shift-state，MapVirtualKeyExW(MAPVK_VK_TO_VSC_EX) 转成 Set-1 make code；识别 E0，E1/未映射/保留键等不应错误当作普通键。使用 ToUnicodeEx 以明确构造的 keyboard state（包括目标的 Caps Lock 等状态）反向核验字符完全一致，Windows 10 1607+ 使用不改变键盘状态的 flag 4；不接受 dead key 返回、额外字符、序列或不确定状态。不为试探注入临时字符。验证失败就放弃该条扫描码计划。
3. 初版支持可验证的无修饰/Shift 标准可打印字符，含字符串、多字符英语提交、大小写、数字、布局适用的标点和空格。Caps Lock 必须按目标有效状态反向校验；GetKeyState/GetKeyboardState 与当前线程消息队列相关，不能把 worker 自身队列状态直接当来宾状态，状态不可靠则该字符不可映射。不得擅自切换 Caps/Num Lock。来宾锁定状态无法从宿主机可靠推知，提示匹配、列入手工验收。
4. Ctrl、Alt、Win 不作为普通字符合成修饰键，以免触发快捷键。对要求 AltGr（布局返回 Ctrl+Alt）的映射，第一阶段拒绝；后续仅对明确支持的布局和真实验收的 Right Alt/AltGr 序列启用，区分真正的 Ctrl+Alt 快捷键，不能释放用户持有的 Ctrl/Alt；仍要通过反向校验。对日文 IME 状态、复杂输入法、死键和组合字符不模拟候选操作，不注入假造拼音/罗马字。
5. 按 Unicode scalar 进行检查，不拆 UTF-16 代理项，不规范化、替换、截断或改变内容。CJK、Emoji、不能单键表达的字符、控制字符（含文本中的 CR/LF/tab）初版保留整个消息的 Unicode 或提示显式 clipboard；功能键 Enter/Tab 由已有 key 路径表达，不能将任意文本中的换行擅自转换为提交表单动作。
6. 例如经验证的 US 布局、无物理修饰键且 Caps Lock 关闭，aA 在兼容路径中规划 a↓ a↑ Shift↓ a↓ a↑ Shift↑。这只是注入计划，不保证来宾输出相同。用 KEYEVENTF_SCANCODE（wVk=0）及必要的 KEYEVENTF_EXTENDEDKEY / KEYEVENTF_KEYUP，保持录入顺序；不要使用 PostMessage、SetForegroundWindow 或模拟输入驱动绕过现有权限。

### 5.3 注入、并发与恢复

- 在 WindowsInputSession 现有序列化锁及正确桌面线程下，先构建完整消息计划，再复查前台根窗口/PID/TID/HKL、会话/桌面 epoch 与授权/暂停状态。发现变化时丢弃尚未发送的计划，提示用户重新输入；绝不将它改投新的焦点。SendInput 本身不绑定 HWND，复查不能完全消除最后一刻焦点竞态，应如实记录这一限制。
- 通过现有 Apply / Record / ReleaseAll 注入，复用 accepted-prefix 记账与清理逻辑。不自行绕过 SendInput 守卫。当前生产注入在 native send 前仍验证 ExpectedInputDesktop；普通和服务路径均保持此约束。
- 合成的 Shift 等仅由本次计划拥有，结束或失败时只清理本次残留；原有 _held 仍维护已接受的键事件。若远端已持有任何会冲突的键/修饰键（包含普通键与临时 Shift），或 GetAsyncKeyState 观测到本地活动修饰键，放弃扫描码规划，不擅自释放或重新按下本机/其他设备的键。与真实本机键盘同时使用发生竞争时采取保守策略，不能用盲目释放所有本地键“修复”输入。
- 同一消息只允许选一种注入路径：在发出任何 native event 前决定扫描码或 Unicode；SendInput 返回 0 或部分接受后不自动转换、重放或推断来宾实际内容。既有清理机制只补发必要 key-up；断线、暂停、焦点/桌面切换、控制回退、授权撤销清理远端持有状态，不重试旧文字。
- 暂定每 1024 UTF-16 单元最多 6× native events，单次消息预检通过后按有限批次（建议 ≤128 events，且只能在完整字符 down/up 与修饰键闭合边界切分）提交；批次之间重查焦点、取消、授权及 epoch。若前半已提交而后半失败，停止并上报「部分/未知」，不继续其他方案。Android 可将长输入按原有 512 上限分块；多个网络消息不保证原子性，提示只重新输入未确认部分，不自动重发整段。实际批大小、执行时间和队列公平性需测量后确定；不要在视频/控制处理锁内 Sleep 或逐键等待来宾响应。

## 6. 安全与性能边界

- 沿用 Host 已有的 AccessGate、InputProtocol、display generation、DesktopPause、输入 desktop epoch、独立显示选择、会话授权、IPC 身份与 worker 生命周期；不把管理员权限等同于控制任意桌面。
- 默认为已授权普通交互桌面才执行兼容转换。禁止在 UAC、登录前、锁屏等路径新增兼容映射或 clipboard；现有允许的 Unicode/物理输入保持原状。
- 不将文本、逐键、窗口标题、进程完整路径、剪贴板内容、密码或可反推出文本的散列写入日志。允许聚合策略及目标类别、事件数、回退原因、规划/注入延迟、接受数和清理结果；使用合成测试文本采样。状态通知不能泄露额外宿主机信息。
- 不为每个字符产生独立网络消息或额外 RTT；沿用已有 text 分块、队列和 QoS。仅兼容文字做规划，普通物理键/鼠标/视频路径不额外查询 Win32 上下文。建议记录 P50/P95 规划耗时、注入耗时、输入到画面延迟与控制 RTT，比较修改前后相同条件（见 [BENCHMARKS](../BENCHMARKS.md)）。初始目标：短输入 ≤16 字符规划 P95 ≤2 ms、普通输入路径无新增 Win32 探测、同带宽下控制 RTT P95 与视频掉帧率无明显退化；这不是实测指标，必须报告设备与样本数。

## 7. 任意 Unicode 的剪贴板补充

已有 [SessionTransfers](../../src/RelaxDesk.Android/Networking/SessionTransfers.cs)、[ClipboardTextProtocol](../../src/RelaxDesk.Core/Clipboard/ClipboardTextProtocol.cs)、[ClipboardContentSession](../../src/RelaxDesk.Core/Clipboard/ClipboardContentSession.cs) 和 [WindowsTextClipboard](../../src/RelaxDesk.Windows/Clipboard/WindowsTextClipboard.cs) 支持文字剪贴板相关链路。优先复用用户主动发送文字至宿主机剪贴板的动作，不另建通道。

- 首版：在输入模式菜单/文字提交窗口给出「发送至远程剪贴板」入口，明确它会修改宿主机当前剪贴板；成功反馈仅在 Host 确认实际写入后显示，无确认机制时只能显示已发送/待确认。发送后用户自行点远端 Ctrl+V，或用虚拟机软件自己的粘贴/共享剪贴板功能。适合中日文、Emoji 与长文本，不自动截取手机剪贴板。
- 若后续添加“一键粘贴”，必须按以下顺序：显式用户操作 → 当前会话同时获准输入和 clipboard.text → 实际 Windows clipboard 写入并收到与当前请求、revision/epoch 绑定的确认 → 复查目标、授权、桌面与剪贴板版本 → 通过原有输入队列发送 Ctrl+V down/up。不能把网络投递完成当作写入完成，也不能依赖固定 sleep。若确认/版本检查在限定时间内失败、剪贴板被替换或目标已改变，停止，由用户决定。
- 用户可以选择不覆盖现有剪贴板。默认不做自动恢复（可能破坏富格式、延迟渲染、文件粘贴及本机用户新复制内容）；若以后实现安全恢复，必须比较所有权与实际写入版本，不覆盖他人后续更新。防止同步回显循环；不保留历史或记录内容。
- 禁止将 Unicode 注入失败自动转为剪贴板写入或 Ctrl+V。VMware Tools、Guest Additions、VMConnect 增强会话等来宾剪贴板共享必须另行启用且被目标允许；关闭共享或基本控制台时 Host 的 clipboard 不必然传进 Guest。明确远程剪贴板与来宾剪贴板是不同边界，不能声称解决任意字符。

## 8. 实施任务与退出标准（给 Codex）

| 阶段 | 变更位置 / 交付件 | 完成条件 |
| --- | --- | --- |
| M0 复现/基线 | 构造无敏感信息的 Host 和 Guest 记事本实验；采样现有 Android 模式、宿主机和来宾布局、实际进程/窗口类及权限；确认 key 与 text 是否走不同路径。 | 普通应用与至少一种实际 VM 控制台对比，记录基线，不把模拟测试称为实机成功。 |
| M1 核心规划 | RelaxDesk.Windows/Input 增加可测试上下文、布局 mapper、planner，集成 WindowsInputSession 普通/提升路径；先用模拟 Win32 API 与非注入 delegate 验证。 | Unicode 基线契约仍通过，扫描码布局验证、焦点变化、部分输入失败/清理、持有修饰键无干扰通过；未知环境继续原策略。 |
| M2 协商与客户端 | RelaxDesk.Core/Input、Protocol、Connection、Host/Media、Session/AdminInput；Android.Media/Input、Android/Input、Menu/Preferences、Android/Networking；Windows Viewer 文字提交。 | 新/旧版本矩阵、会话撤销/显示代次、TCP/QUIC/Relay 切换均通过；复用模式菜单，正常 IME 及实体键无重复或卡键。 |
| M3 自动分类与显式 clipboard | Windows/Input 分类器、现有剪贴板/UI、各语言资源、docs/guides/INPUT.md。先允许已实测规则，未知目标仍可手动。 | 至少 VMware 或另一实际 VM 成功，普通窗口不误识别，所有未支持类别按未知处理；剪贴板权限和内容确认测试通过。 |
| M4 验收发布 | 更新本设计状态、新建 acceptance 记录，保留可关闭 auto 策略；按现有发布流程。 | 确认性能基线及实机矩阵，不把 SendInput 返回值或本地模拟测试当来宾验收。记录未测硬件、未支持布局/模式。 |

建议按阶段小提交，不引入新依赖。每个阶段应运行仓库现有可执行验证入口；检查当前 Program/CI 获取准确命令，使用 AGENTS.md 所述稳定 .NET 11 SDK，不能编造成功或擅自切换预览版。

### 8.1 自动化契约

- [RelaxDesk.Tests/Input/InputChecks.cs](../../src/RelaxDesk.Tests/Input/InputChecks.cs)：input-v2 valid/invalid、模式字段只允许 text、能力缺失、未知模式、最大长度/字符控制、无权限、旧序列、旧 display generation 和控制迁移不重放。
- [RelaxDesk.Windows/Verification/InputContracts.cs](../../src/RelaxDesk.Windows/Verification/InputContracts.cs)：保留现有 NativeInput ABI、中文/代理项 Unicode flags、partial SendInput 和 deferred releases；增加模拟布局 en-US、de-DE（Y/Z）、fr-FR（AZERTY）、日文 JIS 支持子集、Caps/Shift、dead key、AltGr 初版拒绝、焦点/HKL/epoch 改变、注入失败前缀、未持有键不能被释放、完整还原清理。使用现有可注入 sender 验证，不在 CI 无人值守桌面发送真实按键。
- [RelaxDesk.Android.Tests/KeyboardInputEngineTests.cs](../../src/RelaxDesk.Android.Tests/KeyboardInputEngineTests.cs) 和 [ExternalInputTests.cs](../../src/RelaxDesk.Android.Tests/ExternalInputTests.cs)：新旧能力下单字符、多字符、候选提交、composing finish、KeyEvent/CommitText 双路径去重、IME 快捷键、外接键盘+软键盘、粘滞键、后台/断开及恢复。Windows Viewer 统一检查文字提交不改变快捷键行为。
- clipboard：复用 Core/Clipboard 和 Windows 剪贴板契约，覆盖未授权、失效确认、其他应用复制、焦点变化、写入失败、回显去重、网络中断与不重放。
- QA 可用构造快照/模拟查询测试自动规则；真实 HWND、guest 布局和 UIPI 兼容性必须在 Windows 实机单独验证。

### 8.2 真机验收矩阵（待执行）

每行至少分别记录 Auto、扫描码优先、文本输入；条件允许时测试 Windows Viewer 提交文字和 Android Gboard、系统键盘/中文或日文 IME、外接实体键盘。使用合成字符样本，不在生产密码框/终端执行测试。

| 场景 | 内容 / 操作 | 预期 |
| --- | --- | --- |
| Windows 宿主机普通应用（记事本、空白测试编辑器、浏览器普通文本框） | aAzZ09、常用标点、中文、日本語、Emoji、连续提交 512 单元以内和跨块；物理键、快捷键 | Auto/TextInput 与基线一致，文本不变、无重复/卡键/误切换。 |
| VMware Workstation/Player、VirtualBox、Hyper-V VMConnect 普通控制台（分别安装可用者） | 同布局 en-US 的英文、大小写、数字、多字符、已验证标点；功能键、物理键 | 对实际已验证并启用规则的控制台，Auto 与兼容模式均能输入可映射内容；逐项精确比较来宾文本。未测类别不得宣称支持。 |
| 嵌套 MSTSC 及 VM 软件设置对话框 | 同上、焦点切至设置再回到控制台 | 经过验收的控制台可自动选择；普通设置窗不误识别，手动覆盖始终有效。 |
| Host/Guest 非 US 或布局不同 | en-US/de-DE/fr-FR/ja-JP，Caps/Shift、AltGr、IME 关/开 | 相同且已验证布局正确；布局或状态未知明确提示限制，不能宣称宿主映射能保证来宾字符。 |
| 中文/日文/Emoji/复杂组成 | 在普通窗口及 Guest 输入；Guest 共享剪贴板开/关 | 普通 Unicode 不回归；Guest 不可映射不冒充成功，用户主动 clipboard 且 Guest 允许时才可粘贴。 |
| 同时外设、粘滞修饰键 | 按住 Shift/Ctrl、外接键盘重复按键、本机操作 | 保留既有 ownership，避免合成输入改变别人的持有状态，故障后无卡键。 |
| 权限/网络/焦点压力 | 普通 Host、已授权服务路径；暂停/UAC/锁屏/重连；窗口快速切换；模拟 RTT、丢包与文件并发 | 授权和桌面策略不放宽；无跨目标自动重放、无重复文本、清理；对比控制延迟/掉帧。 |
| 版本兼容 | 新 Viewer+旧 Host、旧 Viewer+新 Host、新+新 | 旧语义不变，新模式仅双方协商后可用。 |

发布前最低证据：普通 Windows 记事本中多语种通过；至少一种真实虚拟机来宾中自动/手动模式的已映射字符与多字符提交通过；验证手动强制 Unicode、实体键/快捷键、弱网、权限、部分发送清理。分别列出自动化 pass/fail、实机 pass/fail、未测项、测试环境、性能数据与限制。

## 9. 参考与非目标

- Microsoft Win32 [KEYBDINPUT](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-keybdinput)、[SendInput](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput)、[VkKeyScanExW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-vkkeyscanexw)、[MapVirtualKeyExW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-mapvirtualkeyexw)、[ToUnicodeEx](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-tounicodeex)、[GetKeyboardLayout](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getkeyboardlayout)。
- 可独立调研其他远控的同类兼容性问题，但此设计基于本仓库与公开 Win32 API，禁止直接复制第三方 GPL 实现，遵守 AGENTS.md。本文不依赖其他项目 PR 是否合并。
- 不开发 Windows 虚拟键盘驱动，不改虚拟机内部软件，不通过自动输入脚本或后台消息绕过应用安全，仅在已授权可见的交互目标中注入。未来如果目标是任意字符的来宾可靠输入，需要单独评估 Guest 连接或已授权来宾剪贴板机制。
