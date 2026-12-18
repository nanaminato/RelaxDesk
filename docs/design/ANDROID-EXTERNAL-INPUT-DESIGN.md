# Android 外接键盘、鼠标与触控板输入设计

| 项目 | 内容 |
| --- | --- |
| 状态 | 设计提案，尚未实现；本文不包含运行时代码改动 |
| 适用组件 | Android Viewer（`src/RelaxDesk.Android`、`src/RelaxDesk.Android.Media`） |
| 审查基线 | `main` @ `b3d7aff1`（2026-12-18） |
| 前置文档 | [Android 连接端](../guides/ANDROID-VIEWER.md)、[Android 显示与触控改进](ANDROID-DISPLAY-INPUT.md)、[键盘、输入法与鼠标](../guides/INPUT.md)、[架构](../ARCHITECTURE.md) |
| 取代 | 同名文件的初版英文提纲（见 Git 历史 `18a71b6d`） |

> [!IMPORTANT]
> 本文中标注“**待真机确认**”的平台行为来自 Android 框架源码与公开文档的推断，必须先完成 [M0 输入事件采样](#18-交付计划与退出标准)，在真实 USB OTG / 蓝牙设备上记录事件序列后再定稿实现。任何未经真机验证的路径都不能在验收报告中写为“已验证”。

---

## 1. 背景与范围

Android Viewer 目前以触屏为主要输入方式：直接触控和虚拟触控板两种模式，加上会话键盘条、附加键盘和屏幕外 `RemoteImeEditText` 输入法桥接。用户在平板、折叠屏、Samsung DeX 或 Android 16 桌面窗口模式下连接外接键盘、鼠标和触控板时，现有路径会出现左键语义错误、按键丢失、修饰键卡住、焦点切换后输入残留等问题（详见 [§2](#2-现状分析)）。

本文覆盖以下输入设备：

- USB OTG 有线键盘、鼠标，以及 2.4 GHz 接收器类复合设备。
- 蓝牙 HID 键盘、鼠标。
- 外接触控板，包括键盘保护套触控板和独立触控板。
- 桌面环境：Samsung DeX、Android 16 桌面窗口模式、分屏和自由窗口。
- 手写笔仅做分类和基础路由（作为绝对坐标指针），压感、倾角和笔侧键属于 P2。

Android 系统负责标准 HID 驱动。常规输入**不需要** USB 权限、自定义驱动、无障碍服务或新的第三方依赖。

---

## 2. 现状分析

### 2.1 当前事件路径

```mermaid
flowchart LR
    HW["外接设备 / 触屏"] --> IR["Android InputReader / InputDispatcher"]
    IR -->|"ACTION_DOWN/MOVE/UP"| T["OnStageTouch"]
    IR -->|"HOVER / SCROLL / BUTTON_PRESS"| G["OnStageGenericMotion"]
    IR -->|"KeyEvent（未被焦点 View 消费）"| K["Activity.OnKeyDown/OnKeyUp"]
    IR -->|"IME 提交"| I["RemoteImeEditText → SendBridgedText"]
    T -->|"touchpadMode 分支"| S["RemoteDesktopSession.SendInput"]
    G --> S
    K -->|"AndroidKeyMapper"| S
    I --> S
    S --> P["PressedRemoteInputs（单一聚合）"]
    S --> Q["input-v2 控制队列 → Host"]
```

相关代码：

- 触控与鼠标主键：[RemoteSessionActivity.Input.cs `OnStageTouch`](../../src/RelaxDesk.Android/RemoteSessionActivity.Input.cs#L31-L166)
- 悬停、滚轮与非主键按钮：[RemoteSessionActivity.Input.cs `OnStageGenericMotion`](../../src/RelaxDesk.Android/RemoteSessionActivity.Input.cs#L266-L315)
- 硬件键盘：[RemoteSessionActivity.Input.cs `OnKeyDown/OnKeyUp`](../../src/RelaxDesk.Android/RemoteSessionActivity.Input.cs#L317-L335)、[AndroidKeyMapper.cs](../../src/RelaxDesk.Android/Input/AndroidKeyMapper.cs)
- 输入法桥接与粘滞修饰键：[RemoteSessionActivity.Keyboard.cs](../../src/RelaxDesk.Android/RemoteSessionActivity.Keyboard.cs#L109-L232)、[RemoteImeEditText.cs](../../src/RelaxDesk.Android/RemoteImeEditText.cs)
- 发送与释放：[RemoteDesktopSession.cs `SendInput/ReleaseAllInputs`](../../src/RelaxDesk.Android/Networking/RemoteDesktopSession.cs#L136-L169)、[RemoteInput.cs `PressedRemoteInputs`](../../src/RelaxDesk.Core/Input/RemoteInput.cs#L122-L174)
- 坐标映射：[ViewportMapper.cs](../../src/RelaxDesk.Android.Media/ViewportMapper.cs#L111-L152)

### 2.2 问题清单

| ID | 问题 | 证据 / 推断依据 | 影响 | 级别 |
| --- | --- | --- | --- | --- |
| D1 | 触控板模式下，物理鼠标左键被当作手指处理：按下不发送左键，拖动变为相对移动，抬起才发送一次单击，按住 ≥450 ms 会变成右键，“轻点后再按”会进入拖拽候选 | `OnStageTouch` 的 `touchpadMode` 分支不区分 `ToolType`（L81–L89、L107–L121、L130–L157） | 外接鼠标无法拖选文本、拖动窗口；长按变右键 | P0 |
| D2 | 悬停用绝对坐标，按下后的移动在触控板模式下用相对坐标，光标会跳动 | `HoverMove` 调用 `TryViewToNormalized`，按下后的 `Move` 调用 `TryApplyRelativeDelta` | 拖动起点与悬停位置不一致 | P0 |
| D3 | 右键、中键按下时，触控流可能也会收到 `ACTION_DOWN`，直触模式会额外发送左键按下（**待真机确认**） | Android `CursorInputMapper` 通常把主键、次键、中键都视为指针按下；当前代码在 `ACTION_DOWN` 中无条件发送左键 | 右键可能变成“左键 + 右键” | P0 |
| D4 | 鼠标后退、前进键除了产生 `ACTION_BUTTON_PRESS`，还可能合成 `KEYCODE_BACK` / `KEYCODE_FORWARD` 按键（**待真机确认**）。`KEYCODE_BACK` 未映射，会落到 `base.OnKeyDown`，可能触发本地返回、退出会话 | `AndroidKeyMapper` 未处理 `Back`/`Forward`；框架对鼠标侧键存在按键合成路径 | 点击鼠标侧键可能意外离开会话 | P0 |
| D5 | 硬件键盘只能收到焦点 View 未消费的按键。`RemoteImeEditText` 获得焦点时，可打印字符由 `EditText` 的 `KeyListener` 写入隐藏编辑框，不经过 `InputConnection`，因此不会转发；设备退出触摸模式后，空格或回车可能激活获得焦点的工具栏按钮 | `Activity.OnKeyDown` 位于 View 分发之后；`RemoteInputConnection` 只拦截 IME 调用 | 打开会话键盘后外接键盘打字丢失；可能误触“断开” | P0 |
| D6 | 按键映射不完整，且字母、数字、F1–F12 的 `ScanCode` 为 0。Host 遇到 `ScanCode=0` 时按虚拟键注入，结果依赖 Host 键盘布局 | `AndroidKeyMapper` L16–L30；Windows 注入契约 `Scan:0` 走 VK 路径（`InputContracts.cs`） | 小键盘、PrintScreen、Menu、Pause、ScrollLock、JIS/韩文键不可用；非美式布局行为不一致 | P0 |
| D7 | 按下状态只有一个聚合集合，不区分来源设备。两个键盘同时按住同一个键，或粘滞 Ctrl 与物理 Ctrl 同时存在时，任一方抬起都会让远端提前收到抬起 | `PressedRemoteInputs.Same` 只比较按键标识 | 组合键提前断开；界面粘滞状态与远端不一致 | P0 |
| D8 | 只在 `OnStop` 和触控取消时释放输入；没有处理窗口失焦、`OnTopResumedActivityChanged` 和设备拔出 | `RemoteSessionActivity.OnStop` L355–L367；无 `InputDevice` 监听 | DeX / 分屏中切到其他窗口后，抬起事件发往其他窗口，远端按键卡住 | P0 |
| D9 | 会话层在网络回退、显示拓扑变化时调用 `ReleaseAllInputs`，但 Activity 层的粘滞修饰键标志和手势状态没有同步复位 | `RemoteDesktopSession.Connect.cs` 的 `finally`、`ControlFallbackCommitted`；`RemoteDesktopSession.Media.cs` 收到 `display-state-v2` 时 | 界面显示 Ctrl 仍高亮，但远端已释放 | P1 |
| D10 | 滚轮值逐事件 `Math.Round(axis × 120)`，丢弃小数余量，且没有按设备累积；Android 14+ 外接触控板双指滑动以 `CLASSIFICATION_TWO_FINGER_SWIPE` 分类的移动事件送达，未被识别 | `OnStageGenericMotion` L281–L290 | 高精度滚轮和触控板滚动不连贯或无响应 | P1 |
| D11 | 系统鼠标指针与 `RemoteCursorView` 同时显示，形成双光标 | 未设置 `PointerIcon` | 视觉干扰，点击位置判断困难 | P1 |
| D12 | 映射到的按键在会话尚未就绪或输入挂起时仍返回 `true` 被消费，但不会发送 | `OnKeyDown` 未检查 `CanSendInput`/`InputSuspended` | 连接中、重连中按键既不在本地生效，也不发往远端 | P2 |

---

## 3. 目标与非目标

### 3.1 目标

1. **自动区分输入源**：物理鼠标、外接触控板、物理键盘、触屏手指和手写笔按来源自动路由，不要求用户手动切换设备模式，并支持同时使用。
2. **物理鼠标语义正确**：左键、右键、中键、后退、前进五键的按下和抬起成对、有序、不重复；拖动、双击、悬停与 Windows 本机一致；不受 `touchpadMode` 影响。
3. **物理键盘可靠直通**：按物理位置（扫描码）发送，覆盖标准 104/105 键和 JIS/韩文常用键；修饰键左右区分；不丢键、不重复、不卡键。
4. **保留现有体验**：直接触控、虚拟触控板手势、会话键盘条、附加键盘和输入法文字提交行为保持不变。
5. **安全释放**：任何失焦、拔出、挂起、断开路径都会释放对应来源的已按输入，远端不残留按键。
6. **协议零改动**：复用 `input-v2` 的 `move`、`button`、`wheel`、`key`、`text`、`sas`、`release`，不新增字段。
7. **轻量**：不新增第三方依赖，APK 体积基本不变；平台无关的状态逻辑可在 `RelaxDesk.Android.Tests` 中确定性测试。

### 3.2 非目标

- 不承诺在所有设备上截获 Android 系统保留快捷键（Home、最近任务、`Meta` 系列、OEM 快捷键）。不通过无障碍服务、反射私有 API 或 root 绕过系统策略。
- 不在本阶段实现远端 Windows 键盘布局、CapsLock / NumLock 锁定状态同步。协议中没有锁定状态，P0 只转发按键本身。
- 不实现手柄映射、手写笔压感与倾角、外接显示器路由和多显示器 UX（P2，需单独立项）。
- 不修改 Host 注入逻辑或 `input-v2` 校验规则。
- 不宣称改善端到端延迟；任何延迟结论需要按 [基准计划](../BENCHMARKS.md) 测量。

---

## 4. 平台事实与约束

以下事实决定了设计取舍。标注“待真机确认”的条目在 M0 中逐项采样。

| 主题 | 事实 | 设计含义 |
| --- | --- | --- |
| 按键分发顺序 | `ViewRootImpl` 的输入阶段依次为：Pre-IME（`View.DispatchKeyEventPreIme` / `OnKeyPreIme`）→ IME → Post-IME（`Activity.DispatchKeyEvent` → 焦点 View → `Activity.OnKeyDown`）→ 未处理时的焦点导航与 fallback 按键 | 无编辑器焦点时，在 `Activity.DispatchKeyEvent` 统一拦截；编辑器有焦点时，要绕过 IME 只能在焦点 View 的 Pre-IME 阶段拦截 |
| Fallback 按键 | 应用未消费某些按键时，系统可能执行 fallback 动作（例如 `Escape` 回退为 `Back`） | 同一个按键的按下和抬起必须一并消费，避免触发 fallback |
| 鼠标按钮事件 | `ACTION_BUTTON_PRESS/RELEASE` 经 `OnGenericMotionEvent` 送达，`ActionButton` 标识本次变化的按钮（API 23+）；按钮状态位为 `PRIMARY=1`、`SECONDARY=2`、`TERTIARY=4`、`BACK=8`、`FORWARD=16` | 以 `ButtonState` 差分作为唯一可信来源，按钮事件和触控事件只用于触发对账 |
| 鼠标按下的触控流 | 鼠标按键按下时，触控流会产生 `ACTION_DOWN`，`ToolType=MOUSE`。次键和中键是否也产生 `ACTION_DOWN`（**待真机确认**） | 触控流中的鼠标事件不按“手指”解释，只读取坐标和 `ButtonState` |
| 鼠标侧键合成按键 | 鼠标后退、前进键可能额外合成 `KEYCODE_BACK` / `KEYCODE_FORWARD`，`Source` 为鼠标（**待真机确认**） | 会话中消费来源为鼠标的 `Back`/`Forward` 按键，不触发本地返回 |
| 设备信息 | `InputDevice` 提供 `Sources`、`KeyboardType`、`IsVirtual`、`IsExternal`（API 29，与本项目 `SupportedOSPlatformVersion=29` 一致）、`Id`、`Descriptor` | 分类与所有权按 `DeviceId` 进行，拔出时按 `DeviceId` 释放 |
| 扫描码 | `KeyEvent.ScanCode` 为 Linux evdev 键码。主键区 1–83 与 PC/XT Set 1 扫描码数值一致，扩展键需要显式映射 | 采用“evdev → Set 1”显式查表，`ScanCode=0` 时回退到 `Keycode` 查表 |
| 外接触控板（Android 14+） | 双指滑动以 `CLASSIFICATION_TWO_FINGER_SWIPE` 分类的移动事件送达，位移在 `AXIS_GESTURE_SCROLL_X/Y_DISTANCE`；捏合为 `CLASSIFICATION_PINCH`（`AXIS_GESTURE_PINCH_SCALE_FACTOR`）；三指及以上为 `CLASSIFICATION_MULTI_FINGER_SWIPE`，通常由系统用于导航 | 双指滑动转为远程滚轮；捏合转为本地视图缩放；多指滑动保留给系统 |
| 指针捕获 | `View.RequestPointerCapture()`（API 26）需要窗口焦点；捕获后鼠标事件以 `SOURCE_MOUSE_RELATIVE` 和相对位移送达 `OnCapturedPointerEvent`；失焦时系统自动释放并回调 `OnPointerCaptureChange` | 作为可选 P1 模式，必须提供可靠退出方式 |
| 系统光标 | `View.PointerIcon`（API 24）可设为 `PointerIcon.TypeNull` 隐藏系统光标，或用 `PointerIcon.Create(bitmap, hotX, hotY)` 显示自定义光标 | 用于消除双光标，并评估系统光标显示远程形状 |
| 多窗口 | Android 10+ 多窗口下所有可见 Activity 都处于 resumed 状态，失焦不一定触发 `OnPause`；焦点变化通过 `OnWindowFocusChanged` 和 `OnTopResumedActivityChanged` 通知 | 释放触发点不能只依赖 `OnStop`/`OnPause` |
| 配置变化 | `RemoteSessionActivity` 已声明 `ConfigChanges.Keyboard | KeyboardHidden`，插拔键盘不会重建 Activity | 插拔时通过 `OnConfigurationChanged` 和设备监听更新状态 |
| 大屏方向 | Android 16 起，面向 API 36+ 的应用在最小宽度 ≥600dp 的屏幕上会忽略方向锁定和不可调整大小声明 | DeX 和平板窗口中 `SensorLandscape` 不能作为布局假设，视口与坐标映射必须适配任意窗口尺寸 |
| 系统保留快捷键 | Android 没有供普通应用截获系统快捷键的公开 API；`Meta` 组合、`Alt+Tab`（DeX）等可能在到达应用前被系统处理 | 文档化限制，并提供会话键盘条和本地快捷组合作为替代 |

---

## 5. 总体架构

### 5.1 分层原则

- **平台适配层**（`src/RelaxDesk.Android/Input/`）：读取 `MotionEvent`、`KeyEvent`、`InputDevice`，转换为平台无关的原始值（整数常量、浮点坐标、设备 ID），并调用状态层。只有这一层引用 `Android.Views`。
- **状态层**（`src/RelaxDesk.Android.Media/Input/`，纯 `net11.0`）：分类、按钮对账、按键映射、所有权、滚轮累积、捕获状态机。无 Android 依赖，由 `RelaxDesk.Android.Tests` 直接测试。
- **会话层**（现有 `RemoteDesktopSession`）：保持 `SendInput` / `ReleaseAllInputs` 不变，`PressedRemoteInputs` 作为传输层兜底。

不引入通用插件框架。所有输入处理都在 UI 线程上进行，与现有 `OnStageTouch` 一致，状态对象不需要加锁。

### 5.2 组件

| 组件 | 层 | 职责 |
| --- | --- | --- |
| `AndroidInputRouter` | 适配 | 统一入口。接收 `Touch`、`GenericMotion`、`DispatchKeyEvent`、Pre-IME 按键、`CapturedPointer` 事件，先分类再分派；执行 `CanSendInput`/`InputSuspended` 门控 |
| `InputSourceClassifier` | 状态 | 根据 `Sources`、`ToolType`、`Classification`、`IsVirtual`、`IsExternal` 输出 `InputRoute`：`Finger`、`Stylus`、`Mouse`、`Touchpad`、`Keyboard`、`SystemNavigation`、`Ignore` |
| `TouchInputHandler` | 适配 | 现有直接触控和虚拟触控板逻辑迁出，行为不变；只处理 `Finger` |
| `MouseInputHandler` | 适配 | 绝对坐标映射、悬停、画面外策略、光标图标、滚轮；调用 `MouseButtonReconciler` |
| `MouseButtonReconciler` | 状态 | 每设备保存上一次 `ButtonState`，对新状态求差分，按固定顺序产生按钮按下/抬起 |
| `TouchpadGestureHandler` | 适配 | 处理 Android 14+ 触控板分类事件：双指滑动转滚轮，捏合转本地缩放 |
| `KeyboardInputHandler` | 适配 | 两种键盘模式的拦截与分派；本地控制快捷组合识别 |
| `AndroidKeyTable` | 状态 | evdev 扫描码 → (VK, Set 1 扫描码, Extended)，以及 `Keycode` 回退表；全部以整数常量表达 |
| `InputOwnershipTracker` | 状态 | 以“输入标识 × 所有者”记录按下状态。所有者为 `Device(id)`、`Touch`、`StickyUi`。第一个所有者按下时发送按下，最后一个所有者抬起时发送抬起 |
| `ScrollAccumulator` | 状态 | 每设备、每轴保存余量，支持“标准档位”和“精细”两种输出策略 |
| `PointerCaptureController` | 适配 + 状态 | P1。捕获请求、释放、退出组合、状态提示 |
| `InputDeviceMonitor` | 适配 | 在会话可见期间注册 `InputManager.IInputDeviceListener`，维护设备表，设备移除时通知所有权释放 |
| `InputTrace` | 适配 | 可选诊断，记录脱敏后的事件元数据（见 [§15](#15-诊断与隐私)） |

### 5.3 数据流

```mermaid
flowchart TD
    E["MotionEvent / KeyEvent"] --> R["AndroidInputRouter"]
    R --> GATE{"CanSendInput 且未挂起？"}
    GATE -- "否" --> DROP["仅允许释放类输入；按下类丢弃"]
    GATE -- "是" --> C["InputSourceClassifier"]
    C -->|"Finger"| TH["TouchInputHandler（现有逻辑）"]
    C -->|"Mouse"| MH["MouseInputHandler"]
    C -->|"Touchpad 手势"| TG["TouchpadGestureHandler"]
    C -->|"Keyboard"| KH["KeyboardInputHandler"]
    C -->|"Stylus"| SH["绝对坐标指针（同鼠标左键）"]
    C -->|"SystemNavigation"| SYS["交还系统"]
    MH --> BR["MouseButtonReconciler"]
    KH --> KT["AndroidKeyTable"]
    TH --> OT["InputOwnershipTracker"]
    BR --> OT
    KT --> OT
    SH --> OT
    MH --> SA["ScrollAccumulator"]
    TG --> SA
    OT --> S["RemoteDesktopSession.SendInput"]
    SA --> S
    DEV["InputDeviceMonitor / 生命周期事件"] -->|"ReleaseOwner / ReleaseAll"| OT
```

### 5.4 接入点

| Android 回调 | 现状 | 改动 |
| --- | --- | --- |
| `stage.Touch` | `OnStageTouch` | 改为 `router.OnTouch`；`Finger` 交给 `TouchInputHandler`，`Mouse`/`Stylus` 交给对应处理器 |
| `stage.GenericMotion` | `OnStageGenericMotion` | 改为 `router.OnGenericMotion` |
| `Activity.DispatchKeyEvent` | 未覆写 | 新增；会话可见且无编辑器焦点时拦截全部键盘来源按键 |
| `RemoteImeEditText.DispatchKeyEventPreIme` | 未覆写 | 新增；本地输入法模式下拦截非文字按键 |
| `Activity.OnKeyDown/OnKeyUp` | 映射后发送 | 保留为兜底，不再承担主路径 |
| `stage.CapturedPointer` | 无 | P1 新增 |
| `OnWindowFocusChanged`、`OnTopResumedActivityChanged`、`OnPointerCaptureChanged` | 无 | 新增释放触发点 |

---

## 6. 输入源分类

### 6.1 分类规则

按以下顺序判定，先命中先返回。`InputSourceClassifier` 只接收整数和布尔值，便于测试。

| 顺序 | 条件 | 路由 |
| --- | --- | --- |
| 1 | `KeyEvent` 且 `Keycode` 属于系统保留集合（音量、电源、`Home`、`AppSwitch`、`Assist`、亮度、相机），或来源不是键盘也不是鼠标的 `Back`（导航栏、手势） | `SystemNavigation` |
| 2 | `KeyEvent` 且 `Keycode` 为 `Back`/`Forward`，来源包含 `SOURCE_MOUSE` | `Ignore`（鼠标侧键已经由按钮路径发送） |
| 3 | `KeyEvent` 且设备 `KeyboardType` 为 `Alphabetic`，或来源包含 `SOURCE_KEYBOARD` 且不是虚拟设备 | `Keyboard` |
| 4 | `MotionEvent.Classification` 为 `TwoFingerSwipe` 或 `Pinch`（API 34+） | `Touchpad`（手势） |
| 5 | `Classification` 为 `MultiFingerSwipe` | `SystemNavigation` |
| 6 | 来源为 `SOURCE_MOUSE_RELATIVE`（指针捕获中） | `Mouse`（相对） |
| 7 | `ToolType` 为 `Mouse`，或来源包含 `SOURCE_MOUSE` | `Mouse` |
| 8 | 来源包含 `SOURCE_TOUCHPAD` 且未被系统转换为指针 | `Touchpad`（原始，P1 评估） |
| 9 | `ToolType` 为 `Stylus` 或 `Eraser` | `Stylus` |
| 10 | `ToolType` 为 `Finger` 且来源包含 `SOURCE_TOUCHSCREEN` | `Finger` |
| 11 | 其他 | `Ignore`，`InputTrace` 记录一次未知来源 |

要点：

- 同一设备可以同时具备多种来源标志（例如带触控板的键盘保护套同时报告 `KEYBOARD | MOUSE | TOUCHPAD`）。**按事件分类，不按设备分类**：`KeyEvent` 走键盘路径，`MotionEvent` 走指针路径。
- 对多指 `MotionEvent`，以 `ActionIndex` 对应指针的 `ToolType` 作为本次动作的分类；混合指针（手指 + 手写笔）只在 P2 中处理，P0 中按首个指针分类并记录。
- 分类结果不持久化；每个事件独立分类，避免设备热插拔后的陈旧状态。

### 6.2 与 `touchpadMode` 的关系

`touchpadMode` 只影响 `Finger` 路由。`Mouse`、`Stylus` 和 `Touchpad` 手势始终使用各自的固定语义。工具栏“触控板/直触”按钮的提示文案保持现状，不因外接设备而改变。

---

## 7. 物理鼠标

### 7.1 坐标

- 悬停、按下、拖动统一使用**绝对映射** `ViewportMapper.TryViewToNormalized`，不调用 `TryApplyRelativeDelta`，与 `touchpadMode` 无关。
- 每次移动后调用 `cursorView.UpdateLocalPosition`，并保持 `locallyOwned = true` 的现有语义，远端旧坐标不会覆盖本地预测。
- 同一帧内先发送 `move`，再发送 `button`，保证 Host 在正确位置执行点击（现有非主键路径已遵守，主键路径沿用）。
- 合并移动：若一个 `MotionEvent` 携带历史采样（`HistorySize > 0`），P0 只发送最后一个位置；是否发送历史点由 M0 采样和延迟测量决定。

### 7.2 按钮对账

`MouseButtonReconciler` 对每个设备保存 `lastButtonState`：

```text
OnEvent(deviceId, buttonState, x, y):
    changed = buttonState XOR last[deviceId]
    若 changed == 0：仅按需发送 move
    否则：
        先发送 move(x, y)（若坐标有效）
        对 changed 中“抬起”的位，按 PRIMARY, SECONDARY, TERTIARY, BACK, FORWARD 顺序发送 button Up
        对 changed 中“按下”的位，按同一顺序发送 button Down（画面外不发送新按下，见 7.4）
        last[deviceId] = buttonState
```

- 按钮映射：`PRIMARY → 1`、`SECONDARY → 2`、`TERTIARY → 3`、`BACK → 4`、`FORWARD → 5`，与 Windows Viewer 的 `RichInput` 和 Host `XBUTTON1/2` 一致。
- **触控流、`ACTION_BUTTON_PRESS/RELEASE`、`HoverMove` 都只是对账触发器**。无论 Android 为一次点击发出一个还是两个事件，远端都只收到一次状态变化，从机制上避免 D3 的重复。
- `ACTION_UP`、`ACTION_CANCEL` 到来但 `ButtonState` 仍非零时，以 `ButtonState` 为准；收到 `ACTION_CANCEL` 时视为该设备所有按钮抬起。
- 不再对鼠标左键应用“长按变右键”“轻点后拖拽”“双指右键”等触控手势。双击由 Windows 根据两次点击的时间与位置判定，客户端不合成。

### 7.3 后退与前进键

- 后退、前进只通过按钮路径发送为 `button 4/5`。
- 来源为鼠标的 `KEYCODE_BACK` / `KEYCODE_FORWARD` 在 `DispatchKeyEvent` 中按下和抬起一并消费，不调用 `base`，防止本地返回或退出会话。
- 若 M0 发现某些设备只合成按键、不产生按钮事件，则在该设备上把按键事件转换为 `button 4/5`，并以设备 ID 去重。

### 7.4 画面外行为

| 情况 | 行为 |
| --- | --- |
| 悬停在视频矩形外（黑边、工具栏下方） | 不发送 `move`，本地光标覆盖层隐藏，系统光标恢复显示 |
| 在视频矩形外按下 | 不发送新的按钮按下；事件交给其下的本地 View（例如工具栏） |
| 在矩形内按下后拖出 | 坐标钳制到画面边缘继续发送 `move`，保证拖拽不中断 |
| 在矩形外抬起 | 照常发送抬起，所有已按按钮都能释放 |

### 7.5 光标显示

- 鼠标进入视频矩形时，舞台 View 的 `PointerIcon` 设为 `TypeNull`，只显示 `RemoteCursorView`（已支持远程光标形状同步）；离开矩形时恢复系统光标。
- P1 评估：把远程光标位图通过 `PointerIcon.Create` 设为系统光标。系统光标由合成器绘制，可能比 View 重绘延迟更低。是否采用以 M4 的对比测量为准，结论记录在 [基准计划](../BENCHMARKS.md)。

### 7.6 与触控共存

- 鼠标左键与直触左键都对应远端按钮 1，由 `InputOwnershipTracker` 聚合：两者都抬起后才发送远端抬起。
- 鼠标按钮按住期间，单指直触不再发送新的左键按下（只移动视图或忽略），避免远端出现按下和抬起交错。双指缩放和平移照常可用。
- 触控产生的光标位置与鼠标位置共用 `ViewportMapper` 的光标状态，以最近一次输入为准。

### 7.7 缩放下的边缘平移（P1）

视图放大后，鼠标移到视口边缘 24 dp 内并停留时，按距离比例自动平移视图（与 [Android 显示与触控改进](ANDROID-DISPLAY-INPUT.md) 中“自动平移待后续”对应）。按住按钮拖拽时同样生效。默认开启，可在显示设置中关闭。

---

## 8. 外接触控板

Android 14 起，系统把外接触控板的单指移动转换为指针移动（表现与鼠标一致），点按转换为按钮事件，多指手势以分类事件送达。

| 手势 | 来源事件 | 远端行为 |
| --- | --- | --- |
| 单指移动、点按、按压点击 | 指针事件，`ToolType` 为 `Mouse` 或 `Finger`，来源含 `SOURCE_MOUSE` | 与物理鼠标相同（[§7](#7-物理鼠标)） |
| 双指滑动 | `CLASSIFICATION_TWO_FINGER_SWIPE`，`AXIS_GESTURE_SCROLL_X/Y_DISTANCE` | 经 `ScrollAccumulator` 转为 `wheel`；方向沿用系统“自然滚动”设置后的符号（**待真机确认**） |
| 双指捏合 | `CLASSIFICATION_PINCH`，`AXIS_GESTURE_PINCH_SCALE_FACTOR` | 本地视图缩放，与触屏捏合一致；不发送远端 `Ctrl+滚轮` |
| 三指及以上滑动 | `CLASSIFICATION_MULTI_FINGER_SWIPE` | 交还系统 |
| 双指点按（右键） | 由系统转换为次键按钮事件 | 远端右键 |

- Android 13 及更早版本、OEM 自定义触控板驱动可能直接上报原始多点触控（`SOURCE_TOUCHPAD`）。P0 不处理这类原始事件，只在 `InputTrace` 中记录；是否按虚拟触控板逻辑适配由 M0 采样结果决定。
- 分类事件中的 `ACTION_DOWN`/`ACTION_UP` 不代表按钮按下，`MouseButtonReconciler` 只看 `ButtonState`，不会误发点击。

---

## 9. 物理键盘

### 9.1 两种键盘模式

| 模式 | 进入条件 | 拦截点 | 可打印字符 | 非文字按键 |
| --- | --- | --- | --- | --- |
| **直通模式**（默认） | 会话可见，`RemoteImeEditText` 无焦点（未打开会话键盘） | `Activity.DispatchKeyEvent` | 按扫描码发送 `key`，由远端 Windows 布局和输入法生成字符 | 按扫描码发送 `key` |
| **本地输入法模式** | 用户点击会话栏“键盘”，`RemoteImeEditText` 获得焦点 | `RemoteImeEditText.DispatchKeyEventPreIme` | 交给本地 IME，经 `CommitText` 以 `text` 发送（现有路径） | 在 Pre-IME 阶段拦截，按扫描码发送 `key` |

直通模式与 MSTSC 的扫描码语义一致：远端 Windows 的中文、日文输入法直接处理物理按键，适合外接键盘的大多数场景。本地输入法模式用于用户希望使用本机 IME（例如手机上的拼音词库）的情况。

**本地输入法模式下的“非文字按键”**：方向键、`Home`/`End`/`PageUp`/`PageDown`、`Insert`/`Delete`、`Escape`、`Tab`、F1–F24、`PrintScreen`、`Pause`、`ScrollLock`、`Menu`，以及任何同时按住 `Ctrl`、`Alt`（非 AltGr）或 `Meta` 的组合。`Enter` 和 `Backspace` 在 IME 有组合文字时交给 IME，无组合文字时直通（通过 `InputConnection` 状态判断）。

**模式切换**：

- 打开会话键盘时，先释放直通模式下由键盘设备持有的所有按键，再让编辑器获得焦点；关闭时同理。
- 首次检测到外接键盘（`Configuration.Keyboard` 变为 `Qwerty`，或 `InputDeviceMonitor` 发现外部字母键盘）且会话键盘处于打开状态时，提示一次“已连接外接键盘，关闭会话键盘可直接按物理键输入”。不自动切换模式。

### 9.2 按键映射

`AndroidKeyTable.TryMap(scanCode, keycode, out vk, out set1, out extended)`：

1. `ScanCode` 非 0 且在 evdev 表中：使用表中的 Set 1 扫描码和扩展标志；VK 由同一表给出（用于 `input-v2` 校验和 `PressedRemoteInputs` 标识，Host 在扫描码非 0 时按扫描码注入）。
2. 否则按 `Keycode` 回退表查找，回退表同样给出扫描码；只有确实没有扫描码的键（例如 `Pause`）才发送 `ScanCode=0`。
3. 两者都未命中：不消费该事件，交给系统，`InputTrace` 记录键码（不记录字符）。

映射覆盖范围（完整表见[附录 A](#附录-a按键映射参考)）：

| 分组 | 内容 | 现状 |
| --- | --- | --- |
| 主键区 | 字母、数字、符号、空格、回车、退格、Tab、Esc、CapsLock | 有映射，字母、数字缺扫描码 |
| 修饰键 | 左右 Shift、Ctrl、Alt、Meta | 有 |
| 功能键 | F1–F12 | 有映射，缺扫描码 |
| 功能键扩展 | F13–F24 | 缺 |
| 编辑与导航 | Insert、Delete、Home、End、PageUp、PageDown、方向键 | 有 |
| 系统键 | PrintScreen（`SysRq`）、ScrollLock、Pause/Break、Menu（Apps） | 缺 |
| 小键盘 | 0–9、`.`、`+`、`-`、`*`、`/`、Enter、NumLock | 只有小键盘 Enter |
| ISO / JIS / 韩文 | ISO `102nd`、`Ro`、`Yen`、`Henkan`、`Muhenkan`、`KatakanaHiragana`、`ZenkakuHankaku`、`Hangul`、`Hanja` | 缺 |
| 媒体键 | 播放、音量等 | 不转发，保留给本机 |

扫描码优先的好处：本机 NumLock 状态会改变小键盘的 `Keycode`（例如 `NUMPAD_7` 与 `MOVE_HOME`），但扫描码不变；本机物理布局设置（例如 AZERTY）也不影响远端按键位置，字符由远端布局决定。

### 9.3 修饰键、重复与锁定键

- 左右修饰键分别映射（`0xA0/0xA1`、`0xA2/0xA3`、`0xA4/0xA5`、`0x5B/0x5C`），右 Ctrl、右 Alt、Meta 带扩展标志，右 Shift 不带扩展标志（与 `InputProtocol.KeyMessage` 的处理一致）。
- 自动重复：`RepeatCount > 0` 的按下事件以 `Repeat = true` 发送。所有权表不重复登记，抬起只发送一次。
- 进入窗口时已经按住的键：只收到抬起、没有对应按下的事件直接丢弃，不发送远端抬起，也不交给系统。
- CapsLock、NumLock、ScrollLock：作为普通按键转发，由远端切换自身状态。本机与远端的锁定状态可能不一致，P0 不同步（协议没有对应字段），在用户文档中说明。
- `ACTION_MULTIPLE`（部分键盘或输入工具一次上报多个字符）：读取 `Characters`，以 `text` 发送。
- **与粘滞修饰键的协作**：会话键盘条的粘滞修饰键以 `StickyUi` 作为所有者登记。物理键盘按下普通键并抬起后，若存在 `StickyUi` 修饰键，按现有语义自动释放粘滞状态；物理按住的修饰键不受影响。

### 9.4 与本地输入法共存

- 本地输入法模式下，IME 组合中（`SetComposingText` 尚未提交）收到的 Pre-IME 按键，除快捷组合外都交给 IME，避免打断组合。
- 同一次物理按键不会既发送 `key` 又发送 `text`：直通模式下编辑器无焦点，不存在 `InputConnection`；本地输入法模式下可打印字符只走 IME。
- 设置页、更多操作面板、连接对话框等本地 UI 获得焦点时，`AndroidInputRouter` 不拦截键盘事件，按键在本地界面正常生效。判断依据为：会话舞台可见，且当前焦点为空、舞台或 `RemoteImeEditText`。

### 9.5 系统保留快捷键

以下行为不承诺可用，并在 [Android 连接端](../guides/ANDROID-VIEWER.md) 中说明：

- `Meta`（Windows 键）单独按下或组合（`Meta+D`、`Meta+Tab` 等）可能被系统或启动器处理。
- `Alt+Tab`、`Alt+F4` 在 DeX 和桌面窗口模式中可能由系统处理。
- OEM 快捷键（例如三星 DeX 的 `Meta` 组合、截屏组合）由系统优先处理。

替代方式：会话键盘条中的 `Win`、`Alt` 粘滞键，以及附加键盘。OEM 专有的按键截获接口（例如 DeX 的 Meta 键请求）需要单独调研许可与稳定性，不在本设计范围内，默认不使用反射调用私有 API。

### 9.6 本地控制快捷组合

在直通模式和指针捕获中，提供以下本地组合。识别后不把触发键发往远端，并释放组合中已经发往远端的修饰键：

| 组合 | 行为 | 依据 |
| --- | --- | --- |
| `Ctrl + Alt + Home` | 释放指针捕获、显示会话工具栏 | MSTSC 使用同一组合唤出连接栏 |
| `Ctrl + Alt + End` | 若 `SupportsSecureAttention` 为真，发送 `sas`；否则提示不支持 | MSTSC 使用同一组合发送安全注意序列 |

物理 `Ctrl + Alt + Delete` 按普通按键转发。Windows 不接受注入的 SAS，因此该组合对远端没有效果，这是预期行为。

---

## 10. 滚轮与滚动

`ScrollAccumulator` 按“设备 × 轴”保存余量：

```text
total = remainder + axisValue × 120
标准档位：emit = trunc(total / 120) × 120，remainder = total − emit
精细：    emit = trunc(total)，           remainder = total − emit
单次 emit 钳制到 ±1200（与 TouchpadScrollState.MaximumStep 一致），余量同样钳制
```

- **默认采用标准档位**，与 `TouchpadScrollState` 的现有选择一致：部分旧版 Windows 应用把每条滚轮消息都当作一档，收到部分值时会滚动过快。Host 已接受任意 `-32768..32767` 的值（`InputContracts` 中 `WheelY:23` 可以注入），因此精细模式不需要协议改动。是否开放精细模式由 M4 对比测试决定。
- 符号：`AXIS_VSCROLL` 正值对应向上滚动，与 Windows `WHEEL_DELTA` 正值相同；`AXIS_HSCROLL` 正值对应向右，与 `MOUSEEVENTF_HWHEEL` 正值相同。保持现有符号，在 M0 中用真机核对。
- 外接触控板双指滑动：把 `AXIS_GESTURE_SCROLL_*_DISTANCE`（像素）按 28 dp 一档换算后送入同一个累积器，与触屏虚拟触控板的滚动速度保持一致。
- 设备移除、窗口失焦、分类从滑动结束时，清空对应设备的余量。

---

## 11. 指针捕获（P1）

指针捕获适用于游戏、3D 软件或需要无限相对移动的场景。默认关闭，只在当前会话中有效，不持久化为自动开启。

### 11.1 状态机

```mermaid
stateDiagram-v2
    [*] --> Absolute
    Absolute --> Requested: 用户在更多操作中开启捕获
    Requested --> Captured: OnPointerCaptureChange(true)
    Requested --> Absolute: 请求失败或超时 1 秒
    Captured --> Absolute: Ctrl+Alt+Home / 触屏点击退出按钮
    Captured --> Absolute: 窗口失焦 / 进入后台 / 断开 / 输入挂起
    Captured --> Absolute: OnPointerCaptureChange(false)
    Absolute --> [*]
```

### 11.2 行为

- 捕获事件中的 `X`/`Y`（或 `AXIS_RELATIVE_X/Y`）是相对位移，经 `TryApplyRelativeDelta` 映射（灵敏度复用触控板灵敏度设置），按钮仍由 `MouseButtonReconciler` 处理。
- 捕获期间系统光标隐藏，只显示 `RemoteCursorView`，不发送悬停事件。
- 进入捕获时显示 3 秒提示：“鼠标已锁定。按 Ctrl+Alt+Home 或点按屏幕上的退出按钮释放。”触屏不受捕获影响，屏幕右上角始终保留一个可点击的退出按钮。
- 退出捕获前先释放该鼠标设备持有的所有按钮。
- 设备不支持或请求被拒绝时，回到绝对模式并提示一次。

---

## 12. 状态所有权与生命周期安全

### 12.1 `InputOwnershipTracker`

```text
Identity：key → (ScanCode, Extended)，ScanCode 为 0 时用 VirtualKey；button → Button
Owner：  Device(deviceId) | Touch | StickyUi

Press(owner, input)    → 若该 Identity 之前没有任何所有者：返回 input（发送按下）
                          否则：仅登记，返回空
Repeat(owner, input)   → 若 owner 已登记：返回 input（Repeat = true）
Release(owner, input)  → 若 owner 未登记：返回空（丢弃孤立抬起）
                          移除 owner；若已无所有者：返回 Up
ReleaseOwner(owner)    → 返回该所有者唯一持有的全部 Up（逆序）
ReleaseAll()           → 返回所有 Up（逆序），清空
Reset()                → 只清空本地状态，不返回输入（会话层已经发送过释放时使用）
```

- `RemoteDesktopSession` 中的 `PressedRemoteInputs` 保持不变，作为传输层兜底。正常情况下两者一致，所有权表负责多来源聚合。
- 会话层主动调用 `ReleaseAllInputs`（网络回退、显示拓扑变化，见 D9）时，新增 `InputsReleased` 事件。Activity 收到后在 UI 线程执行 `tracker.Reset()`、清空粘滞修饰键标志与高亮、清空 `MouseButtonReconciler` 和 `ScrollAccumulator`，保证界面与远端一致。

### 12.2 释放触发点

| 触发 | 动作 |
| --- | --- |
| `InputDeviceMonitor.OnInputDeviceRemoved(id)` | `ReleaseOwner(Device(id))`，清除该设备的按钮状态和滚轮余量 |
| `OnWindowFocusChanged(false)` | `ReleaseAll()`、释放指针捕获、清空手势状态（保留粘滞修饰键界面状态但释放远端，回到焦点后不自动恢复） |
| `OnTopResumedActivityChanged(false)` | 同上 |
| `OnStop`（现有） | 同上，并关闭键盘（现有逻辑） |
| `MotionEvent` `ACTION_CANCEL` | 按来源：`Touch` 或该鼠标设备的 `ReleaseOwner` |
| `InputSuspended` 由假变真、`CanSendInput` 变假 | `ReleaseAll()`；会话层兜底发送 |
| 断开、返回列表、`OnDestroy`（现有 `StopSession`） | `ReleaseAll()` 后取消会话 |
| 键盘模式切换（[§9.1](#91-两种键盘模式)） | `ReleaseOwner` 键盘设备 |
| 指针捕获结束 | `ReleaseOwner` 该鼠标设备 |

释放必须在本地状态上**无条件执行**：即使传输不可用、`SendInput` 返回失败，本地所有权表也要清空，避免恢复连接后发送陈旧的抬起。Host 侧在会话断开时释放所有注入输入，这一点由 Host 现有契约保证，本设计不改动；M5 验收中通过“拔线时按住按键”场景确认。

### 12.3 门控

- 按下类输入（`key` 按下、`button` 按下、`move`、`wheel`、`text`）只在 `CanSendInput && !InputSuspended` 时处理。
- 抬起类输入总是交给所有权表；所有权表决定是否发送，会话层 `SendInput` 再按自身条件决定是否入队。
- 门控关闭时，映射到的按键仍然消费（避免本地误触发 fallback），但不发送；系统保留键不受影响（修复 D12 的同时不改变本地导航）。

---

## 13. 桌面模式与多窗口

- **窗口尺寸**：DeX、Android 16 桌面窗口和分屏中，Activity 可能以任意尺寸、任意宽高比显示。`ViewportMapper` 已基于视图尺寸计算，改动重点是在 `OnConfigurationChanged` 和布局变化后重新计算视口，并确认鼠标坐标在窗口缩放后仍然对齐。
- **焦点**：多窗口下窗口失焦不一定触发 `OnPause`，必须依赖 [§12.2](#122-释放触发点) 中的焦点回调。
- **方向**：在大屏上不要依赖 `SensorLandscape`；窗口可能是竖向。验收矩阵包含竖向窗口。
- **鼠标进入与离开窗口**：`ACTION_HOVER_EXIT` 时隐藏本地光标覆盖层，不发送 `move`；按住按钮拖出窗口时 Android 会继续向本窗口发送事件直到抬起，按 [§7.4](#74-画面外行为) 钳制。
- **键盘快捷键帮助**：覆写 `OnProvideKeyboardShortcuts`，在系统快捷键帮助（`Meta + /`）中列出 `Ctrl+Alt+Home`、`Ctrl+Alt+End`，便于用户发现。

---

## 14. 设置与界面

新增设置保存在现有 `relaxdesk_input_v1` 偏好中，全部有安全默认值：

| 设置 | 选项 | 默认 | 阶段 |
| --- | --- | --- | --- |
| 外接键盘输入方式 | 直通物理按键 / 使用本机输入法 | 直通物理按键 | P0 |
| 鼠标滚轮 | 标准档位 / 精细 | 标准档位 | P1（M4 测试后决定是否开放） |
| 放大时鼠标贴边自动平移 | 开 / 关 | 开 | P1 |
| 指针捕获 | 仅在“更多操作”中按会话开启 | 关 | P1 |

界面原则：

- 不新增常驻按钮。指针捕获入口放在“更多操作 → 输入”。
- 首次在会话中检测到外接鼠标或键盘时，各显示一次简短提示，说明“鼠标直接点击，不受触控板模式影响”“关闭会话键盘可直接用物理键盘输入”。提示是否已显示保存在本机。
- 设置页新增“输入设备”只读列表（名称、类型、外接或内置），帮助用户和验收人员确认设备识别结果。不显示设备描述符等可追踪标识。
- 所有新增文案按现有 `AndroidStrings` 补齐五种界面语言。

---

## 15. 诊断与隐私

`InputTrace` 仅在“诊断日志”开启时工作（复用 `DiagnosticLogPreference`），写入 Android 日志，单次会话最多记录 2000 条，之后只记录计数。

| 记录 | 不记录 |
| --- | --- |
| 时间戳、设备 ID、来源标志、`ToolType`、`Classification`、动作、`ActionButton`、`ButtonState`、分类结果、是否消费 | 坐标（只记录是否在视频矩形内） |
| 非打印键的 `Keycode` 与 `ScanCode`、`RepeatCount`、修饰状态 | 可打印字符键的键码与扫描码（统一记为 `printable`）、IME 文本 |
| 重复抑制次数、孤立抬起次数、释放触发原因与释放数量 | 设备描述符、序列号 |

可打印键脱敏是为了防止诊断日志成为键盘记录。`RemoteInput.ToString()` 已对按键、文字和位置脱敏，`InputTrace` 不得绕过这一约定输出 `RemoteInput` 内容。

M0 采样使用同一个 `InputTrace`，采样结果整理为[附录 B](#附录-b事件序列样例) 格式，附在验收记录中。

---

## 16. 协议与 Host 影响

- 不改动 `input-v2`。所有输出都满足 `InputProtocol.Valid`：`button` 取值 1–5；`wheel` 取值在 `-32768..32767` 且不同时为 0；`key` 的 `VirtualKey` 取值 1–254，`ScanCode` 取值 0–255，抬起时不带重复标志。
- 扫描码路径：Host `WindowsInputPlan` 在 `ScanCode != 0` 时按扫描码注入（`KEYEVENTF_SCANCODE`，扩展键附加 `KEYEVENTF_EXTENDEDKEY`），否则按虚拟键注入。本设计让绝大多数按键走扫描码路径，与 Windows Viewer 的物理键盘行为一致。
- `Pause` 在 Host 中被强制为 `ScanCode = 0`（`InputProtocol.KeyMessage`），Android 端同样发送 `VK 0x13, ScanCode 0`。
- 不需要 Host 版本协商；旧版 Host 同样能处理上述输入。

---

## 17. 测试与验收

### 17.1 自动化测试（`RelaxDesk.Android.Tests`）

运行：`dotnet run --project src/RelaxDesk.Android.Tests -c Release`

| 被测对象 | 用例 |
| --- | --- |
| `InputSourceClassifier` | 鼠标、触控板、触屏、手写笔、键盘的来源与 `ToolType` 组合；混合来源标志；虚拟键盘；鼠标来源的 `Back`/`Forward`；导航栏 `Back`；三种触控板分类；未知来源 |
| `MouseButtonReconciler` | 单键按下抬起；同一状态重复上报不重复发送；多键同时变化的顺序；`ACTION_CANCEL` 释放全部；画面外不产生新按下但产生抬起；设备之间互不影响 |
| `touchpadMode` 无关性 | 两种模式下同一鼠标事件序列产生完全相同的远端输出 |
| `AndroidKeyTable` | evdev 表逐项校验扫描码与扩展标志；`Keycode` 回退；右 Shift 非扩展；`Pause` 无扫描码；未知键不映射；每一项输出都通过 `InputProtocol.Valid` |
| `InputOwnershipTracker` | 两设备同键聚合；粘滞 Ctrl 与物理 Ctrl 交错；孤立抬起丢弃；重复不重复登记；`ReleaseOwner` 只释放独占项；`ReleaseAll` 逆序；`Reset` 不输出 |
| `ScrollAccumulator` | 小数余量累积；正负号；两种策略；单次上限；按设备隔离；重置 |
| 本地控制组合 | `Ctrl+Alt+Home`、`Ctrl+Alt+End` 识别后不转发触发键并释放已转发修饰键；不支持 SAS 时不发送 `sas` |
| 指针捕获状态机（P1） | 请求、成功、失败、超时、各退出路径；退出时释放按钮 |

测试只依赖整数常量（Android `MotionEvent`、`InputDevice`、`KeyEvent` 常量值稳定），不需要模拟器。

### 17.2 模拟器测试

在 Android 模拟器上用 `adb shell input keyevent`、`adb shell input mouse` 检查路由接线、焦点拦截和生命周期释放。模拟器测试**不能**替代物理 HID 测试，验收记录中单独列出。

### 17.3 真机手动矩阵

设备维度：至少一台手机和一台平板；Android 14 以下与 Android 14 及以上各一台；有条件时包括 DeX 或 Android 16 桌面窗口模式。

| 外设 | 必测项 |
| --- | --- |
| USB OTG 鼠标、蓝牙鼠标、2.4 GHz 接收器 | 两种触控模式下：悬停、左键单击、双击、拖选文本、拖动窗口、右键菜单、中键、后退与前进（不离开会话）、垂直与水平滚轮、按住按钮拖出视频矩形和窗口、画面外点击工具栏 |
| USB OTG 键盘、蓝牙键盘 | 字母数字、符号、F1–F12、小键盘（NumLock 开与关）、方向与编辑键、`PrintScreen`、`Menu`、`Ctrl/Shift/Alt` 左右组合、`Ctrl+C/V/Z/A`、`AltGr` 字符、远端中文与日文输入法、按住自动重复、`Meta` 与 `Alt+Tab` 的实际表现（记录是否被系统截获） |
| 外接触控板 | 单指移动与点按、双指滑动滚动（方向）、双指点按右键、捏合缩放视图、三指手势交还系统 |
| 组合与共存 | 鼠标和触屏同时操作；物理 Ctrl 与粘滞 Ctrl 交错；打开会话键盘后外接键盘打字（本地输入法模式）；设置页中键盘输入不被拦截 |
| 安全释放 | 按住按键或鼠标键时：拔出设备、断开蓝牙、切到其他窗口（DeX/分屏）、按 Home 进入后台、锁屏、断网重连、Host 停止共享；确认远端无卡键（远端用记事本、画图或按键测试工具观察） |
| 指针捕获（P1） | 开启、相对移动、`Ctrl+Alt+Home` 退出、触屏按钮退出、失焦自动退出 |

### 17.4 验收记录

每条记录包含：Android 设备型号与版本、外设型号与连接方式、RelaxDesk 两端版本、Host Windows 版本与键盘布局、测试项、结果（通过 / 失败 / 未测）、`InputTrace` 摘要。未执行的项写“未测”，不推断结果。记录追加到本文末尾“实施与验证记录”一节。

---

## 18. 交付计划与退出标准

| 里程碑 | 内容 | 退出标准 |
| --- | --- | --- |
| **M0 事件采样** | 实现 `InputTrace` 和设置页“输入设备”列表；在至少两台真机、USB 与蓝牙鼠标键盘、一块外接触控板上采样 | 回答 [§19](#19-风险与待决问题) 中 Q1–Q5，结论写入本文；不改变输入行为 |
| **M1 基础设施** | `InputSourceClassifier`、`InputOwnershipTracker`、`InputDeviceMonitor`、焦点与设备移除释放、`InputsReleased` 事件 | 自动化测试通过；真机“安全释放”行全部通过；现有触控行为无回归 |
| **M2 物理鼠标** | `MouseInputHandler`、`MouseButtonReconciler`、侧键消费、画面外策略、隐藏系统光标、滚轮余量累积 | 自动化测试通过；真机鼠标行全部通过，且两种触控模式结果一致 |
| **M3 物理键盘** | `DispatchKeyEvent` 与 Pre-IME 拦截、两种键盘模式、`AndroidKeyTable`、本地控制组合 | 自动化测试通过；真机键盘行通过；会话键盘与附加键盘无回归 |
| **M4 P1 增强** | 指针捕获、外接触控板分类手势、精细滚动对比、系统光标显示远程形状对比、贴边自动平移、DeX 与桌面窗口验证 | 各对比项附测量数据；指针捕获退出路径全部通过 |
| **M5 文档与验收** | 更新 [Android 连接端](../guides/ANDROID-VIEWER.md) 和 [键盘、输入法与鼠标](../guides/INPUT.md)；完成完整矩阵 | 矩阵每项都有“通过 / 失败 / 未测”结论和设备信息 |
| P2 | 手写笔压感与按键、手柄、外接显示器与多显示器 UX | 单独排期，可能需要协议决策 |

M1–M3 可分别作为独立 PR，每个 PR 保持构建通过、测试通过，并附带相应的真机记录或明确的“未测”说明。

---

## 19. 风险与待决问题

| ID | 问题 | 处理方式 |
| --- | --- | --- |
| Q1 | 鼠标次键、中键按下是否也在触控流中产生 `ACTION_DOWN` | M0 采样。`ButtonState` 对账在两种情况下都正确，只影响是否需要额外过滤 |
| Q2 | 鼠标侧键是否合成 `KEYCODE_BACK/FORWARD`，以及顺序是在按钮事件之前还是之后 | M0 采样。§7.3 的消费规则在两种顺序下都成立 |
| Q3 | 键盘保护套触控板（例如三星 Book Cover）在 Android 13 及以下是否上报原始多点触控 | M0 采样；必要时 P1 适配为虚拟触控板语义 |
| Q4 | 本地输入法模式下，Gboard、搜狗、三星输入法对物理键盘按键的处理是否一致；Pre-IME 拦截是否影响其物理键盘组合输入 | M3 真机验证；不一致时把“直通”作为唯一推荐方式 |
| Q5 | 鼠标滚轮与触控板滚动方向在“自然滚动”系统设置下的符号 | M0 采样；必要时按来源设置独立方向 |
| Q6 | DeX 下指针捕获是否可用、是否与 DeX 自身的鼠标锁定冲突 | M4 验证；不可用时在 DeX 中隐藏入口 |
| Q7 | 高频鼠标（1000 Hz）在 UI 线程上的处理开销与控制队列压力 | M2 中统计每秒 `move` 数和控制队列丢弃数；必要时按显示帧率合并 |
| Q8 | `PointerIcon.TypeNull` 在部分 OEM 上不生效 | M2 真机验证；不生效时保留双光标并记录限制 |
| R1 | 物理键盘直通后，用户在会话中无法用键盘操作本地界面 | 本地 UI 获得焦点时不拦截；提供 `Ctrl+Alt+Home` 唤出工具栏；触屏和鼠标始终可以点击工具栏 |
| R2 | 按扫描码发送后，非美式 Host 布局上的字符与用户预期不同 | 这是与 MSTSC 一致的预期行为；用户文档说明远端布局决定字符，需要本机布局时使用本地输入法模式 |
| R3 | 扩展映射表出错导致按错键 | 表格逐项测试，并在验收中用远端按键测试工具核对每一组 |

---

## 20. 代码改动清单

| 文件 | 改动 |
| --- | --- |
| `src/RelaxDesk.Android.Media/Input/InputSourceClassifier.cs` | 新增 |
| `src/RelaxDesk.Android.Media/Input/MouseButtonReconciler.cs` | 新增 |
| `src/RelaxDesk.Android.Media/Input/InputOwnershipTracker.cs` | 新增 |
| `src/RelaxDesk.Android.Media/Input/ScrollAccumulator.cs` | 新增；`TouchpadScrollState` 保持不变或改为复用 |
| `src/RelaxDesk.Android.Media/Input/AndroidKeyTable.cs` | 新增，整数常量表 |
| `src/RelaxDesk.Android/Input/AndroidKeyMapper.cs` | 改为调用 `AndroidKeyTable` 的薄封装，或删除 |
| `src/RelaxDesk.Android/Input/AndroidInputRouter.cs`、`MouseInputHandler.cs`、`KeyboardInputHandler.cs`、`TouchpadGestureHandler.cs`、`InputDeviceMonitor.cs`、`InputTrace.cs` | 新增 |
| `src/RelaxDesk.Android/RemoteSessionActivity.Input.cs` | 触控逻辑迁入 `TouchInputHandler`（行为不变），删除直接的鼠标与键盘处理 |
| `src/RelaxDesk.Android/RemoteSessionActivity.Keyboard.cs` | 粘滞修饰键改为通过 `InputOwnershipTracker`（所有者 `StickyUi`） |
| `src/RelaxDesk.Android/RemoteImeEditText.cs` | 覆写 `DispatchKeyEventPreIme` |
| `src/RelaxDesk.Android/RemoteSessionActivity.cs` | `DispatchKeyEvent`、焦点回调、设备监听注册与注销 |
| `src/RelaxDesk.Android/Networking/RemoteDesktopSession.cs` | 新增 `InputsReleased` 事件，在 `ReleaseAllInputs` 中触发 |
| `src/RelaxDesk.Android/SettingsActivity.cs` | “外接键盘输入方式”和“输入设备”列表 |
| `src/RelaxDesk.Android/Localization/AndroidStrings.cs` 及资源 | 新增文案，五种语言 |
| `src/RelaxDesk.Android.Tests/ExternalInputTests.cs` | 新增，覆盖 [§17.1](#171-自动化测试relaxdeskandroidtests) |
| `docs/guides/ANDROID-VIEWER.md`、`docs/guides/INPUT.md` | M5 更新用户说明与限制 |

---

## 附录 A：按键映射参考

evdev 键码（`KeyEvent.ScanCode`）到 Windows Set 1 扫描码。主键区 evdev 1–83 与 Set 1 的 `0x01–0x53` 数值相同，下表仅列出需要特别处理或当前缺失的项。实现时以 Microsoft《Keyboard Scan Code Specification》和 Linux `input-event-codes.h` 逐项核对，标注“待核对”的项在 M3 中用真机与远端按键测试工具确认后才能合入。

| 键 | evdev | Set 1 | Extended | VK | 备注 |
| --- | --- | --- | --- | --- | --- |
| 字母 A–Z、数字 0–9 等主键区 | 1–83 | 同值 | 否 | 按位置 | 补齐当前缺失的扫描码 |
| ISO 102nd（`<>` 键） | 86 | `0x56` | 否 | `0xE2` | |
| F11 / F12 | 87 / 88 | `0x57` / `0x58` | 否 | `0x7A` / `0x7B` | |
| 小键盘 7/8/9、4/5/6、1/2/3、0、`.` | 71–73、75–77、79–83 | 与 evdev 同值 | 否 | `0x60–0x69`、`0x6E` | NumLock 状态由远端决定 |
| 小键盘 `*` / `-` / `+` | 55 / 74 / 78 | `0x37` / `0x4A` / `0x4E` | 否 | `0x6A` / `0x6D` / `0x6B` | |
| NumLock | 69 | `0x45` | 否 | `0x90` | |
| ScrollLock | 70 | `0x46` | 否 | `0x91` | |
| 小键盘 Enter | 96 | `0x1C` | 是 | `0x0D` | |
| 右 Ctrl | 97 | `0x1D` | 是 | `0xA3` | |
| 小键盘 `/` | 98 | `0x35` | 是 | `0x6F` | |
| PrintScreen（SysRq） | 99 | `0x37` | 是 | `0x2C` | |
| 右 Alt / AltGr | 100 | `0x38` | 是 | `0xA5` | |
| Home / Up / PageUp | 102 / 103 / 104 | `0x47` / `0x48` / `0x49` | 是 | `0x24` / `0x26` / `0x21` | |
| Left / Right | 105 / 106 | `0x4B` / `0x4D` | 是 | `0x25` / `0x27` | |
| End / Down / PageDown | 107 / 108 / 109 | `0x4F` / `0x50` / `0x51` | 是 | `0x23` / `0x28` / `0x22` | |
| Insert / Delete | 110 / 111 | `0x52` / `0x53` | 是 | `0x2D` / `0x2E` | |
| Pause / Break | 119 | — | — | `0x13` | E1 序列；按 Host 约定发送 `ScanCode = 0` |
| 左 Meta / 右 Meta | 125 / 126 | `0x5B` / `0x5C` | 是 | `0x5B` / `0x5C` | 可能被系统截获 |
| Menu（Compose / Apps） | 127 | `0x5D` | 是 | `0x5D` | |
| 右 Shift | 54 | `0x36` | **否** | `0xA1` | 与 `InputProtocol.KeyMessage` 一致 |
| JIS `Ro`（`\_`） | 89 | `0x73` | 否 | `0xC1` | 待核对 VK |
| JIS `KatakanaHiragana` | 93 | `0x70` | 否 | `0x15` | 待核对 |
| JIS `Henkan` / `Muhenkan` | 92 / 94 | `0x79` / `0x7B` | 否 | `0x1C` / `0x1D` | |
| JIS `Yen` | 124 | `0x7D` | 否 | `0xDC` | 待核对 VK |
| JIS `ZenkakuHankaku` | 85 | `0x29` | 否 | `0xF3`/`0xF4` | 待核对；与 `Grave` 共用扫描码 |
| 韩文 `Hangul` / `Hanja` | 122 / 123 | `0xF2` / `0xF1`（或 `E0 72` / `E0 71`） | 待核对 | `0x15` / `0x19` | 待核对；只有按下码 |
| F13–F24 | 183–194 | `0x64–0x6E`、`0x76` | 否 | `0x7C–0x87` | 待核对 |

`Keycode` 回退表用于 `ScanCode = 0` 的设备（部分蓝牙键盘、虚拟键盘、`adb` 注入），覆盖范围与上表相同，并为每个键给出相同的扫描码。

---

## 附录 B：事件序列样例

M0 采样按以下格式记录（示例为预期形态，并非实测）：

```text
# 设备：<型号> Android <版本>；外设：<型号>（USB OTG）
# 动作：在视频区域内单击右键
t=0.000 dev=7 src=MOUSE tool=MOUSE  HOVER_MOVE        btn=0x00 inside=1
t=0.120 dev=7 src=MOUSE tool=MOUSE  BUTTON_PRESS      action_btn=0x02 btn=0x02 inside=1
t=0.121 dev=7 src=MOUSE tool=MOUSE  DOWN              btn=0x02 inside=1      # Q1：是否出现
t=0.210 dev=7 src=MOUSE tool=MOUSE  BUTTON_RELEASE    action_btn=0x02 btn=0x00 inside=1
t=0.211 dev=7 src=MOUSE tool=MOUSE  UP                btn=0x00 inside=1
=> 远端：move, button(2, down), button(2, up)；重复抑制 2 次

# 动作：按鼠标后退键
t=1.000 dev=7 src=MOUSE tool=MOUSE  BUTTON_PRESS      action_btn=0x08 btn=0x08
t=1.000 dev=7 src=MOUSE             KEY_DOWN          keycode=BACK            # Q2：是否出现及顺序
t=1.080 dev=7 src=MOUSE tool=MOUSE  BUTTON_RELEASE    action_btn=0x08 btn=0x00
t=1.080 dev=7 src=MOUSE             KEY_UP            keycode=BACK
=> 远端：button(4, down), button(4, up)；KEY BACK 已消费，本地未返回
```

---

## 实施与验证记录

### 2026-12-18 初始实现（M0–M4 核心路径）与自动化契约验证

已完成平台无关状态层与 Android 平台路由层的初始实现：

- **纯 `net11.0` 状态层**（`src/RelaxDesk.Android.Media/Input/`）：`InputSourceClassifier`、`MouseButtonReconciler`、`InputOwnershipTracker`、`ScrollAccumulator`、`AndroidKeyTable`（evdev 优先 + Keycode 回退，覆盖 104/105 键、小键盘、F1–F24、JIS/韩文常用键及 `Pause` 特殊约定）、`PointerCaptureStateMachine`。
- **Android 平台层**（`src/RelaxDesk.Android/Input/`、`Storage/`、`RemoteSessionActivity*.cs`、`RemoteImeEditText.cs`、`SettingsActivity.cs`、`RemoteDesktopSession.cs`）：`AndroidInputRouter`、`InputDeviceMonitor`、`InputTrace`、`ExternalInputPreferences`、薄封装 `AndroidKeyMapper`、会话层 `InputsReleased` 同步事件、焦点/顶层恢复/设备移除安全释放、Pre-IME 非文字键拦截、Android 14+ 触控板分类手势、P1 指针捕获入口与触屏退出按钮、放大贴边自动平移、设置页外接键盘模式与输入设备只读列表，以及五种语言本地化文案。
- **自动化验证**：
  - `dotnet run --no-restore --project src/RelaxDesk.Android.Tests -c Release` 通过：新增 `ExternalInputTests` **323 项外设输入契约**全部通过，既有全部 Android 托管测试无回归。
  - `dotnet build src/RelaxDesk.Android -c Release --no-restore -p:SkipProbeAssetCheck=true` 通过：**0 警告、0 错误**。
- **待真机验证（未测）**：USB OTG / 蓝牙 / 2.4 GHz 物理键鼠、外接触控板（含 Android 14+ 分类手势与自然滚动符号）、Samsung DeX / Android 16 桌面窗口模式、指针捕获真机行为、以及 M0 采样项 Q1–Q8 均需在目标物理设备上实测并补录结果。

### 2026-12-18 SM-X510 + scrcpy UHID 真机部分验收与 M0 采样

- **环境**：Samsung SM-X510（Android 16 / API 36），安装 commit `0464f3a9` 构建的 Release APK（`com.relaxdesk.viewer.probe-Signed.apk`），通过 `scrcpy 5.0.1 --keyboard=uhid --mouse=uhid` 挂载内核 UHID 键盘（`dev=28`，`Sources: KEYBOARD`，`KeyboardType: 2`）与鼠标（`dev=29`，`Sources: MOUSE`），连接真实 Windows Host（HEVC 2560×1440，TCP/TLS）。
- **已验证通过（基于用户反馈 + `adb logcat -s RelaxDesk.Input` 5,961 条采样）**：
  - **零崩溃**：全程 `AndroidRuntime:E` 为 `0`。
  - **鼠标主键双流去重**：SM-X510（Android 16）每次左键点击确实同时触发 Touch `Down(btn=0x1)` 与 GenericMotion `ButtonPress(abtn=0x1, btn=0x1)`，`MouseButtonReconciler` 正常去重（`dupBtn=58`）。
  - **鼠标悬停与滚轮**：`HoverEnter`/`HoverMove`/`HoverExit`（49 次 `ButtonPress`、41 次 `Scroll`）路由到 `Mouse`，无异常。
  - **物理键盘直通与隐私脱敏**：94 条键盘事件走 `passthrough`（真实 evdev 扫描码，如 Left Shift `sc=42`、Enter `sc=28`、Backspace `sc=14`）；可打印键均脱敏为 `printable`；音量键（`kc=24`）正确交还系统（`mode=sys route=SystemNavigation consumed=0`）。
  - **孤立抬起与生命周期释放**：实测捕获并抑制了 2 次孤立 Enter `Up`（`orphanUp=2`）；`window_focus_lost`、`top_resumed_lost`、`open_session_keyboard`、`reset_touch_input` 共触发 22 次释放，无残留按键；单会话日志上限 2000 条（`trace_limit_reached`）生效。
- **本次未测项**：鼠标右键/中键/侧键（Q1/Q2 仍待采样）、指针捕获、外接触控板多指手势（Q3/Q5）、物理 USB OTG / 蓝牙键鼠与 DeX 桌面模式（Q4/Q6/Q7）。
