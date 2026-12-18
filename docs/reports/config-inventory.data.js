/* =========================================================================
     单一数据源 (Single Source of Truth)
     修改 / 新增配置节点：直接编辑下面的 RELAXDESK_CONFIG_TREE 即可！
     所有统计数字、D3 节点图、大纲树、多选项矩阵、缺口梳理板都会自动重新生成。

     叶子节点字段 Schema:
     {
       id: "全局唯一英文ID，保持稳定以关联本地计划和备注",
       name: "中文显示名",
       status: "multi" | "single" | "gap" | "hardcoded" | "boundary",
       hasMultiOptions: true | false,   // 若即使属于 gap/hardcoded 也含多个离散可选项，请标 true！
       code: "C# 属性 / JSON 键 / CLI 参数 / 环境变量",
       type: "Enum / Boolean / Integer / Float / String / List / Object",
       defaultVal: "当前默认值",
       options: [                       // 多选项数组（可选）
         { value: "枚举或值", label: "说明", isDefault: true }
       ],
       scope: "作用域（全局 / 每设备 / 会话运行时 / Host 策略 / 服务端 / 构建）",
       storage: "持久化位置（JSON / 注册表 / SharedPreferences / Env / CLI / 仅内存 / 硬编码）",
       file: "源码路径:行号",
       desc: "配置作用说明",
       auditBucket: "ui_gap" | "env_cli_only" | "hardcoded_candidate" | "intentional_boundary", // 可选，进入梳理板
       suggestion: "为什么现在是默认选择 & 开放配置/改造建议"
     }
========================================================================== */

window.RELAXDESK_CONFIG_TREE = {
  id: "root",
  name: "RelaxDesk 配置体系",
  desc: "全项目配置项、多选项枚举、UI 遗漏项与隐式默认策略的分层树谱",
  children: [
    // =========================================================================
    // 域 1：通用共享（跨角色）
    // =========================================================================
    {
      id: "domain-shared",
      name: "1. 通用共享（外观 / 语言 / 诊断）",
      desc: "Windows Host、Windows Viewer 与 Android 共用或语义对齐的基础应用偏好",
      children: [
        {
          id: "shared-l10n",
          name: "界面语言与本地化",
          children: [
            {
              id: "shared-desktop-language",
              name: "桌面界面语言",
              status: "multi",
              hasMultiOptions: true,
              code: "LocalizationManager.CurrentLanguageCode / LanguageCode",
              type: "多选字符串（内置 + 自定义 JSON）",
              defaultVal: "跟随系统 UI 语言（回退 en）",
              options: [
                { value: "zh-CN", label: "简体中文" },
                { value: "en", label: "English（回退默认）", isDefault: true },
                { value: "ja", label: "日本語" },
                { value: "fr", label: "Français" },
                { value: "es", label: "Español" },
                { value: "locales/*.json", label: "自动扫描外部自定义语言包（≤1 MiB）" }
              ],
              scope: "Windows Host & Viewer 共享全局",
              storage: "%LOCALAPPDATA%\\RelaxDesk\\language.json",
              file: "src/RelaxDesk.Core/Localization/LocalizationManager.cs:8-59,174-227",
              desc: "控制桌面端所有绑定文本的实时语言切换，支持投放第三方翻译包。",
              suggestion: "已完整暴露在 HostShell 与 Viewer 设置页；Host 与 Viewer 共享同一文件。"
            }
          ]
        },
        {
          id: "shared-appearance",
          name: "外观与主题",
          children: [
            {
              id: "shared-desktop-theme",
              name: "桌面外观主题",
              status: "multi",
              hasMultiOptions: true,
              code: "AppearanceTheme / DesktopAppearance",
              type: "Enum (4 选 1)",
              defaultVal: "Light",
              options: [
                { value: "Light", label: "明亮浅色", isDefault: true },
                { value: "Dark", label: "深色暗黑" },
                { value: "Forest", label: "林间绿" },
                { value: "Peach", label: "蜜桃粉" }
              ],
              scope: "Windows 全局（Host 与 Viewer 分别独立保存）",
              storage: "注册表 HKCU\\Software\\RelaxDesk\\Appearance (Host / Viewer)",
              file: "src/SharedUI/DesktopAppearance.cs:11-54; Core/Presentation/AppearancePalette.cs:3",
              desc: "动态切换全局 Fluent 颜色画刷，但桌面端尚无类似 Android 的「跟随系统」选项。",
              auditBucket: "hardcoded_candidate",
              suggestion: "可考虑像 Android 一样新增 System（跟随 Windows 系统深浅色）选项，而不强制默认 Light。"
            }
          ]
        },
        {
          id: "shared-diagnostics",
          name: "诊断与日志策略",
          children: [
            {
              id: "shared-desktop-loglevel",
              name: "桌面文件诊断日志级别",
              status: "multi",
              hasMultiOptions: true,
              code: "DiagnosticLogLevel (Host / Viewer)",
              type: "Enum (3 选 1)",
              defaultVal: "Host: Standard / Viewer: Off",
              options: [
                { value: "Off", label: "关闭文件日志（Viewer 默认）", isDefault: true },
                { value: "Standard", label: "标准事件日志（Host 默认）" },
                { value: "Detailed", label: "详细高频采样日志（收包/光标/帧组/分阶段耗时）" }
              ],
              scope: "Windows 全局（Host 与 Viewer 独立）",
              storage: "%LOCALAPPDATA%\\RelaxDesk\\preferences\\{host|viewer}-diagnostic-logging[.off|.detailed]",
              file: "src/RelaxDesk.Windows/Diagnostics/DiagnosticLogSetting.cs:3-54; SharedUI/DiagnosticLogToggle.cs:9-40",
              desc: "控制 host.log / host-shell.log / viewer.log 的写入级别。",
              suggestion: "已通过标记文件机制暴露于两端 UI。"
            },
            {
              id: "shared-log-rotation",
              name: "诊断日志轮转与诊断包裁剪上限",
              status: "hardcoded",
              code: "DiagnosticFileLog / SessionDiagnosticBundle",
              type: "硬编码常量",
              defaultVal: "单文件 2 MiB / 保留 3 归档 / 队列 64 / 诊断 ZIP 尾 128 KiB (128 条)",
              scope: "Windows 全局",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Windows/Diagnostics/DiagnosticFileLog.cs; Viewer/Diagnostics/SessionDiagnosticBundle.cs:33-34",
              desc: "固定单日志文件体积、归档份数与导出诊断 ZIP 的尾部日志窗口大小。",
              auditBucket: "hardcoded_candidate",
              suggestion: "长时排查偶发故障时 2 MiB×3 可能过小，可评估在高级诊断里开放日志保留上限。"
            }
          ]
        }
      ]
    },

    // =========================================================================
    // 域 2：Windows 连接端 (RelaxDesk.Viewer)
    // =========================================================================
    {
      id: "domain-viewer",
      name: "2. Windows 连接端（RelaxDesk.Viewer）",
      desc: "设备库全局设置、每台计算机独立配置（SavedComputer + ViewerPreferences）及会话运行时控制",
      children: [
        {
          id: "viewer-library",
          name: "设备库与全局设置",
          children: [
            {
              id: "viewer-listview",
              name: "设备列表视图形态",
              status: "multi",
              hasMultiOptions: true,
              code: "SavedComputers.ListView",
              type: "Boolean（UI 二选一）",
              defaultVal: "false（卡片视图）",
              options: [
                { value: "false", label: "卡片视图（支持显示缩略图）", isDefault: true },
                { value: "true", label: "紧凑列表视图" }
              ],
              scope: "Viewer 设备库全局",
              storage: "%LOCALAPPDATA%\\RelaxDesk\\preferences\\devices.json",
              file: "src/RelaxDesk.Viewer/Devices/ComputerManagerWindow.xaml.cs:37-39,147-148",
              desc: "切换设备管理器主列表为卡片网格或列表行。"
            },
            {
              id: "viewer-thumbnails",
              name: "保存远程桌面缩略图",
              status: "gap",
              code: "SavedComputers.SaveThumbnails",
              type: "Boolean",
              defaultVal: "false",
              scope: "Viewer 设备库全局",
              storage: "devices.json + device-thumbnails/<Id>.png (≤240×135)",
              file: "src/RelaxDesk.Viewer/Devices/ComputerManagerWindow.xaml:291-294; ViewerWindow.ControlLoop.cs:324-328",
              desc: "在设备卡片上保存并展示最近桌面快照（关闭时清空）。",
              auditBucket: "ui_gap",
              suggestion: "⚠️ 仅 CPU 位图路径会截帧保存；默认 GPU(D3D11) 渲染路径永不生成缩略图，建议支持 GPU 缩略图抓帧或在 UI 明确提示。"
            },
            {
              id: "viewer-sort",
              name: "设备列表排序方式",
              status: "gap",
              hasMultiOptions: true,
              code: "ComputerManagerWindow.sort",
              type: "多选下拉 (2 选 1)",
              defaultVal: "0（按名称）",
              options: [
                { value: "0", label: "按名称排序", isDefault: true },
                { value: "1", label: "按最近连接排序" }
              ],
              scope: "仅当前窗口内存（不持久化）",
              storage: "未持久化（重启复位为按名称）",
              file: "src/RelaxDesk.Viewer/Devices/ComputerManagerWindow.xaml.cs:53,163-182",
              desc: "控制设备库卡片/列表的排序规则。",
              auditBucket: "ui_gap",
              suggestion: "ListView 已持久化到 devices.json，而排序选择未持久化，建议一并写入 SavedComputers。"
            },
            {
              id: "viewer-directories",
              name: "自建目录服务器清单（含系统代理开关）",
              status: "single",
              code: "SavedComputers.DirectoryServers / DeviceDirectorySettings",
              type: "对象列表（≤100 项）",
              defaultVal: "[]（单项 UseSystemProxy 默认 true）",
              scope: "Viewer 设备库全局（旧独立窗另有注册表 DirectoryPreferences）",
              storage: "devices.json / HKCU\\Software\\RelaxDesk\\DeviceDirectory",
              file: "src/RelaxDesk.Viewer/Devices/ComputerLibrary.cs:97-124; SharedUI/DeviceDirectoryWindow.cs:14-342",
              desc: "维护 HTTPS 目录服务器 Origin、ServerId、TOFU 证书指纹及是否走本机系统代理。"
            },
            {
              id: "viewer-presence",
              name: "后台设备在线状态探测",
              status: "hardcoded",
              code: "ComputerPresence",
              type: "硬编码定时器与并发策略",
              defaultVal: "每 15s 刷新 / 单台 3s 超时 / 4 并发 / 连续 2 次失败判离线",
              scope: "Viewer 设备库全局",
              storage: "代码硬编码（不可关闭）",
              file: "src/RelaxDesk.Viewer/Devices/ComputerManagerWindow.xaml.cs:205; Devices/ComputerPresence.cs:55-84",
              desc: "设备管理器打开时自动轮询每台主机的 TLS host-status-v1 或目录租约状态。",
              auditBucket: "hardcoded_candidate",
              suggestion: "在按流量计费网络或大设备列表场景下无法关闭/调慢探测，建议开放「自动检测在线状态」开关与间隔。"
            },
            {
              id: "viewer-legacy-history",
              name: "旧版独立窗口连接历史与登录名记忆",
              status: "single",
              code: "RememberConnections / ConnectionHistoryStore / LoginNames",
              type: "Boolean + 列表（≤20 条）",
              defaultVal: "RememberConnections = true",
              scope: "独立 ViewerWindow 兼容模式",
              storage: "connections.json & viewer.json",
              file: "src/RelaxDesk.Viewer/Connection/ConnectionHistoryUi.cs:11-73; ViewerPreferencesStore.cs:34,51",
              desc: "控制独立启动窗口记录最近连接端点与对应用户名；首次无 devices.json 时自动迁移。"
            }
          ]
        },
        {
          id: "viewer-per-computer",
          name: "单设备连接与路由（SavedComputer）",
          children: [
            {
              id: "viewer-pc-identity",
              name: "设备名称、主地址/Relay、用户名与凭据",
              status: "single",
              code: "Name / Endpoint / Relay / UserName / CredentialId / Favorite",
              type: "字符串 + 端点/Relay 互斥 + 凭据管理器",
              defaultVal: "Port = 48200 / Remember = false / Favorite = false",
              scope: "每台设备（Per-Computer）",
              storage: "devices.json（密码仅存 Windows Credential Manager）",
              file: "src/RelaxDesk.Windows/Connection/SavedComputerStore.cs:7-66",
              desc: "单台远程计算机的基础身份、直连或目录路由、登录名、收藏标记与安全密码存储。"
            },
            {
              id: "viewer-path-pref",
              name: "连接路径策略",
              status: "multi",
              hasMultiOptions: true,
              code: "SavedComputer.PathPreference (ConnectionPathPreference)",
              type: "Enum (4 选 1)",
              defaultVal: "Automatic",
              options: [
                { value: "Automatic", label: "自动（直连竞速优先，失败回退 Relay）", isDefault: true },
                { value: "DirectOnly", label: "仅直连（禁止走 Relay）" },
                { value: "RelayOnly", label: "仅 Relay（仅 Relay 设备可选）" },
                { value: "SpecifiedDirect", label: "指定唯一直连地址（需填 RequiredDirectEndpoint）" }
              ],
              scope: "每台设备（可随 .relaxdesk.json 导入导出）",
              storage: "devices.json",
              file: "src/RelaxDesk.Core/Connection/ConnectionPathPreference.cs:3-9; ViewerWindow.ComputerConnection.cs:84-89",
              desc: "显式控制多地址/Relay 设备的选路行为，防止误走慢速中继或内网错误路由。"
            },
            {
              id: "viewer-additional-routes",
              name: "备用直连地址、指定地址与目录别名",
              status: "single",
              code: "AdditionalEndpoints / RequiredDirectEndpoint / AdditionalDirectoryAliases",
              type: "端点列表（各 ≤15 项）",
              defaultVal: "null",
              scope: "每台设备",
              storage: "devices.json",
              file: "src/RelaxDesk.Windows/Connection/SavedComputerStore.cs:11-16,46-57",
              desc: "为同一台 Host 配置多网卡/内外网备用地址与多目录服务器别名（别名要求指纹一致）。"
            },
            {
              id: "viewer-conn-file",
              name: "连接配置文件导入/导出（.relaxdesk.json）",
              status: "single",
              code: "ComputerConnectionFile (v1)",
              type: "版本化 JSON（≤32 KiB）",
              defaultVal: "Version = 1（导出剥离密码/LoginNames/MicrophoneDeviceId）",
              scope: "跨设备配置分发",
              storage: "用户指定 .relaxdesk.json 文件",
              file: "src/RelaxDesk.Windows/Connection/ComputerConnectionFile.cs:23-112",
              desc: "支持分享连接配置与偏好，导入时强制人工独立核对 64 位 SHA-256 指纹。"
            }
          ]
        },
        {
          id: "viewer-video",
          name: "视频画质、编解码与自适应（ViewerPreferences）",
          children: [
            {
              id: "viewer-experience-preset",
              name: "画面体验档位（一键预设）",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.ExperiencePreset (VideoExperiencePreset)",
              type: "Enum (6 选 1)",
              defaultVal: "Office（新设备 OfficeDefaults）",
              options: [
                { value: "Office", label: "办公：30fps / 8M / 原分辨率 / 自适应开 / GPU开", isDefault: true },
                { value: "TextClarity", label: "文字清晰：30fps / 16M / 自适应关 / H.264 4:4:4 开" },
                { value: "Motion", label: "视频流畅：60fps / 30M / 优先硬编 / 峰值受限 VBR" },
                { value: "LowBandwidth", label: "省流弱网：15fps / 2M / 720p / 自适应开" },
                { value: "Compatibility", label: "兼容模式：30fps / 6M / 1080p / 纯软编+软解+CBR+位图" },
                { value: "Custom", label: "自定义（手动改任一联动参数时自动切换）" }
              ],
              scope: "每台设备 + 会话工具栏可切换",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/VideoExperiencePresets.cs:5-49",
              desc: "一次联动写入帧率、码率、分辨率、自动画质、4:4:4、编解码偏好、码控、GPU 与缩放。"
            },
            {
              id: "viewer-picture-mode",
              name: "画面模式（编码族组合）",
              status: "multi",
              hasMultiOptions: true,
              code: "UI pictureMode → CodecPreference + RgbLossless + H264444",
              type: "UI 5 选 1（底层 Enum VideoCodecPreference + 2 Bool）",
              defaultVal: "标准画质（自动，优先 H.265）",
              options: [
                { value: "0: Auto", label: "标准画质（自动协商，硬件支持时优先 H.265，失败回退 H.264）", isDefault: true },
                { value: "1: Hevc", label: "仅 H.265 (HEVC)（CodecPreference=Hevc）" },
                { value: "2: H264", label: "仅 H.264 4:2:0（CodecPreference=H264）" },
                { value: "3: RgbLossless", label: "RGB 像素无损（Deflate BGRA + 分块/帧间差分）" },
                { value: "4: H264444", label: "H.264 4:4:4（高色度文字清晰，需外部 FFmpeg）" }
              ],
              scope: "每台设备（下次连接生效）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:10,45-47; ViewerWindow.xaml:170-180",
              desc: "决定会话协商使用的核心视频编码族。"
            },
            {
              id: "viewer-fps",
              name: "视频帧率上限",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.FramesPerSecond",
              type: "离散预设下拉（协议范围 5..144）",
              defaultVal: "30 FPS",
              options: [
                { value: "15", label: "15 FPS（省流/静态办公）" },
                { value: "30", label: "30 FPS（默认）", isDefault: true },
                { value: "60", label: "60 FPS（流畅，触发 Host WGC 高频间隔）" },
                { value: "120", label: "120 FPS（高刷屏）" },
                { value: "144", label: "144 FPS（最高协议上限）" }
              ],
              scope: "每台设备 + 会话工具栏实时热更新",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:38; ViewerPreferencesUi.cs:114-115",
              desc: "设定目标帧率；开启自动画质时作为动态帧率上限。JSON 中若含其他 5..144 值会自动追加显示。"
            },
            {
              id: "viewer-bitrate",
              name: "视频目标码率",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.Bitrate",
              type: "离散预设下拉（协议范围 0.1..100 Mbps）",
              defaultVal: "8 Mbit/s (8,000,000)",
              options: [
                { value: "0.5M", label: "0.5 Mbit/s" },
                { value: "1M", label: "1 Mbit/s" },
                { value: "2M", label: "2 Mbit/s" },
                { value: "8M", label: "8 Mbit/s（默认）", isDefault: true },
                { value: "20M", label: "20 Mbit/s" },
                { value: "40M", label: "40 Mbit/s" },
                { value: "60M", label: "60 Mbit/s" },
                { value: "100M", label: "100 Mbit/s（协议上限）" }
              ],
              scope: "每台设备 + 会话工具栏实时热更新",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Viewer/Session/VideoBitrateChoices.cs:3-9; ViewerPreferencesStore.cs:39",
              desc: "控制 H.264/HEVC 编码目标码率，或在 CQ 模式下作为预算上限。预设档位的 6/16/30M 会动态追加。"
            },
            {
              id: "viewer-max-height",
              name: "视频分辨率上限",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.VideoMaximumHeight",
              type: "离散多选 (5 选 1)",
              defaultVal: "null（原始分辨率）",
              options: [
                { value: "null", label: "原始分辨率（不缩放）", isDefault: true },
                { value: "720", label: "720p (1280×720 框内等比)" },
                { value: "1080", label: "1080p" },
                { value: "1440", label: "1440p (2K)" },
                { value: "2160", label: "2160p (4K)" }
              ],
              scope: "每台设备 + 会话工具栏实时热更新",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Core/Media/VideoSettings.cs:28; ViewerPreferencesStore.cs:40",
              desc: "限制 Host 编码输出的短边最大高度（仅标准 H.264/HEVC 路径生效）。"
            },
            {
              id: "viewer-auto-quality",
              name: "自动画质开关与降分辨率开关",
              status: "single",
              code: "AutomaticVideoQuality / AutomaticResolutionReduction",
              type: "2 × Boolean",
              defaultVal: "AutoQuality=true (OfficeDefaults), AutoResReduce=true",
              scope: "每台设备（AutoQuality 工具栏可实时切换；AutoResReduce 仅编辑页可见）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:41,43",
              desc: "根据 RTT、丢包、Host 背压和软编 CPU 压力动态调节帧率、码率和分辨率。"
            },
            {
              id: "viewer-auto-pref",
              name: "自动画质偏好策略",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.AutomaticQualityPreference",
              type: "Enum (2 选 1)",
              defaultVal: "Smoothness",
              options: [
                { value: "Smoothness", label: "流畅优先（初始 8 Mbps、拥塞降 ×3/4、6 健康窗升档）", isDefault: true },
                { value: "Bandwidth", label: "省流优先（初始 4 Mbps、拥塞降 ÷2、8 健康窗升档）" }
              ],
              scope: "每台设备（会话工具栏未暴露）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Core/Media/AutomaticVideoQuality.cs:9,28,152-177",
              desc: "在画质流畅度与带宽克制之间选择自适应算法的激进程度。"
            },
            {
              id: "viewer-encoder-pref",
              name: "Host 编码器偏好",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.EncoderPreference (VideoEncoderPreference)",
              type: "Enum (3 选 1)",
              defaultVal: "Auto",
              options: [
                { value: "Auto", label: "自动（由 Host 按采集路径决定）", isDefault: true },
                { value: "HardwarePreferred", label: "优先硬件（允许 CPU 帧上传给硬件编码器）" },
                { value: "SoftwareOnly", label: "仅软件（同时禁止协商 HEVC）" }
              ],
              scope: "每台设备（随 VideoProfile 握手下发，受 Host 策略夹取）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Core/Media/VideoProfile.cs:3-8; ViewerPreferencesStore.cs:29",
              desc: "让用户按驱动兼容性/画质需求主动选择软硬编码路径。"
            },
            {
              id: "viewer-decode-mode",
              name: "Viewer 本地解码模式",
              status: "gap",
              hasMultiOptions: true,
              code: "ViewerPreferences.DecodeMode (VideoDecodeMode)",
              type: "Enum (3 选 1)",
              defaultVal: "Auto",
              options: [
                { value: "Auto", label: "自动（当前与 HardwarePreferred 行为完全一致）", isDefault: true },
                { value: "HardwarePreferred", label: "优先硬件（失败回退软解）" },
                { value: "Software", label: "仅软件（强制关闭 GPU 渲染与 HEVC）" }
              ],
              scope: "每台设备（下次连接生效）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:12,28; ViewerWindow.SessionSetup.cs:185,194",
              desc: "控制 Viewer 解码器路径（Media Foundation 硬解 vs 软解）。",
              auditBucket: "ui_gap",
              suggestion: "⚠️ 代码中仅判断 DecodeMode == Software，导致 Auto 与 HardwarePreferred 无实质区别；建议明确定义两者差异（或合并/引入纯硬件不回退用于排障）。"
            },
            {
              id: "viewer-rate-control",
              name: "H.264 4:2:0 码率控制模式",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.VideoRateControl (VideoRateControlPreference)",
              type: "Enum (4 选 1)",
              defaultVal: "Auto",
              options: [
                { value: "Auto", label: "自动（由编码器决定，通常 CBR）", isDefault: true },
                { value: "ConstantBitrate", label: "固定码率 (CBR)" },
                { value: "ConstrainedVariableBitrate", label: "峰值受限可变码率 (Peak VBR)" },
                { value: "ConstantQuality", label: "恒定质量 (CQ，解锁 VideoQualityQp)" }
              ],
              scope: "每台设备（高级页，握手下发）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Core/Media/VideoProfile.cs:10; ViewerWindow.xaml:231-240",
              desc: "向 Host MFT 请求码控模式，MFT 不支持时自动回退并回报实际生效模式。"
            },
            {
              id: "viewer-qp-gop",
              name: "恒定质量 QP 与关键帧 GOP 间隔",
              status: "single",
              code: "VideoQualityQp (0|1..51) / VideoGopSeconds (0|1..10s)",
              type: "2 × 范围整数（下拉）",
              defaultVal: "0（自动）",
              scope: "每台设备（高级页，握手下发）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Core/Media/VideoProfile.cs:14-24; ViewerPreferencesUi.cs:109-113",
              desc: "QP 仅在 ConstantQuality 模式下生效（0 时 Host 默认 QP=24）；GOP 控制关键帧秒数。"
            },
            {
              id: "viewer-auto-internals",
              name: "自动画质采样窗/阈值与分辨率阶梯",
              status: "hardcoded",
              code: "AutomaticVideoQuality / RelayVideoBudget",
              type: "硬编码算法参数",
              defaultVal: "采样≥4s / 冷却10s / 丢包≥5% / RTT≥1.8×min+40ms / <5M→720p,<12M→1080p",
              scope: "Core 媒体自适应引擎",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Core/Media/AutomaticVideoQuality.cs:14-200; RelayVideoBudget.cs:22-189",
              desc: "决定弱网降档灵敏度、恢复速度与 Relay 初始 1.5 Mbps 起步码率。",
              auditBucket: "hardcoded_candidate",
              suggestion: "高级网络场景（如高延迟但高带宽的跨洋专线）可能误判 RTT 抖动降档，可评估提供「激进/平衡/保守」档位或最低码率下限。"
            }
          ]
        },
        {
          id: "viewer-rendering",
          name: "渲染显示、缩放与多显示器",
          children: [
            {
              id: "viewer-gpu-vsync-fs",
              name: "GPU 渲染 / 垂直同步 / 全屏启动",
              status: "single",
              code: "Gpu / VerticalSync / FullScreen",
              type: "3 × Boolean",
              defaultVal: "Gpu=true, VerticalSync=false, FullScreen=true",
              scope: "每台设备（编辑页「显示」）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:23,25,26",
              desc: "控制 D3D11 零读回子 HWND 渲染、DXGI Present VSync(关闭时启用 AllowTearing) 与连接后自动全屏。"
            },
            {
              id: "viewer-scaling-filter",
              name: "画面缩放过滤模式",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.ScalingFilter (VideoScalingFilter)",
              type: "Enum (3 选 1)",
              defaultVal: "Automatic",
              options: [
                { value: "Automatic", label: "自动（1:1 走最近邻，缩放走高质量双线性）", isDefault: true },
                { value: "Linear", label: "线性过滤（平滑）" },
                { value: "NearestNeighbor", label: "最近邻（锐利像素边缘）" }
              ],
              scope: "每台设备",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Media/D3D11Renderer.cs:42; ViewerPreferencesStore.cs:27",
              desc: "同时作用于 GPU 着色器采样器与 WPF 位图渲染器。"
            },
            {
              id: "viewer-zoom",
              name: "画面缩放比例",
              status: "gap",
              hasMultiOptions: true,
              code: "ViewerPreferences.Zoom (ViewportOptions)",
              type: "预设 + 自定义范围（0=适应窗口，25..400%）",
              defaultVal: "100（1:1 物理像素）",
              options: [
                { value: "0", label: "适应窗口（保持比例）" },
                { value: "50 / 75", label: "缩小 50% / 75%" },
                { value: "100", label: "100%（1:1 物理像素，默认）", isDefault: true },
                { value: "125 / 150 / 200 / 300 / 400", label: "放大预设（支持 25–400% 自定义输入）" }
              ],
              scope: "每台设备（会话工具栏可调并落盘，但编辑对话框未暴露）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:37; SessionToolbar.xaml.cs:217-231",
              desc: "控制远程画面缩放比；可在连接后于工具栏修改。",
              auditBucket: "ui_gap",
              suggestion: "编辑计算机对话框「显示」页未暴露默认缩放模式（如很多用户想预选「适应窗口」），建议补充。"
            },
            {
              id: "viewer-preferred-display",
              name: "首选远程显示器记忆",
              status: "gap",
              code: "SavedComputer.PreferredDisplay",
              type: "字符串（\"all\" 或 64 位显示器 Identity Hash）",
              defaultVal: "null（沿用 Host 初始选择）",
              scope: "每台设备（仅会话切换后自动记录）",
              storage: "devices.json",
              file: "src/RelaxDesk.Windows/Connection/SavedComputerStore.cs:14,44-45; Viewer/Rendering/DisplayInput.cs:103-113",
              desc: "下次连接该设备时自动恢复上次手动选中的物理显示器或全部显示器。",
              auditBucket: "ui_gap",
              suggestion: "编辑计算机对话框无法查看或清除已记住的首选显示器，建议增加状态显示与「重置为默认」按钮。"
            },
            {
              id: "viewer-follow-window-res",
              name: "随窗口调整编码分辨率 & 逐屏独立窗口",
              status: "gap",
              code: "_followWindowResolution / DisplayWindows.windowsOpen",
              type: "2 × Boolean（仅会话态）",
              defaultVal: "均为 false（防抖 400ms，独立流上限 2 路）",
              scope: "仅当前会话内存（不持久化）",
              storage: "未持久化",
              file: "src/RelaxDesk.Viewer/Rendering/VideoSettingsSession.cs:16,170; DisplayWindows.cs:66",
              desc: "前者按窗口物理高度自动请求 720p~2160p/原画；后者为多显示器打开独立窗口（超限布局最多 2 路独立流）。",
              auditBucket: "ui_gap",
              suggestion: "习惯窗口模式办公的用户每次连接都要重新勾选「随窗口调整分辨率」，建议持久化到 ViewerPreferences；多屏超过 2 路独立流上限也可评估是否可配。"
            },
            {
              id: "viewer-maximize-behavior",
              name: "最大化强制无边框全屏 & 默认窗口尺寸",
              status: "hardcoded",
              code: "FullscreenPresentation / ViewerWindow",
              type: "硬编码交互行为",
              defaultVal: "已连接时点最大化强切无边框全屏；窗口默认 1100×750",
              scope: "Viewer 窗口行为",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Viewer/Session/FullscreenPresentation.cs:44-48",
              desc: "在会话连接状态下点击标题栏最大化按钮会直接进入全屏，无法普通窗口最大化保留任务栏。",
              auditBucket: "hardcoded_candidate",
              suggestion: "部分用户希望最大化时保留本地任务栏，可增加「最大化窗口时自动进入全屏」开关，并记住上次窗口几何尺寸。"
            }
          ]
        },
        {
          id: "viewer-transport",
          name: "传输协议、文件限速与重连",
          children: [
            {
              id: "viewer-network-mode",
              name: "媒体传输模式",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.Network (NetworkMode)",
              type: "Enum / Int 0..2 (3 选 1)",
              defaultVal: "0 (Auto)",
              options: [
                { value: "0: Auto", label: "自动（优先 QUIC/UDP，失败/高丢包自动回退 TCP 并后台恢复）", isDefault: true },
                { value: "1: Tcp", label: "仅 TCP + TLS" },
                { value: "2: Udp", label: "仅 UDP (QUIC)（⚠️ 经 Relay 连接时会被代码静默降级为 Auto）" }
              ],
              scope: "每台设备（编辑页「高级」）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:35; ViewerWindow.ComputerConnection.cs:397",
              desc: "选择视频与媒体附件通道使用的传输协议策略。"
            },
            {
              id: "viewer-file-rate",
              name: "文件传输限速档位",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.FileRate",
              type: "离散多选 Int 0..7 (8 选 1)",
              defaultVal: "0（20 MiB/s）",
              options: [
                { value: "0", label: "20 MiB/s（默认）", isDefault: true },
                { value: "1", label: "4 MiB/s" },
                { value: "2", label: "1 MiB/s" },
                { value: "3", label: "256 KiB/s" },
                { value: "4", label: "50 MiB/s" },
                { value: "5", label: "100 MiB/s" },
                { value: "6", label: "250 MiB/s" },
                { value: "7", label: "不限速 (0)" }
              ],
              scope: "每台设备（编辑页「高级」）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Viewer/Transfers/FileSession.cs:28-29; ViewerWindow.xaml:271-281",
              desc: "限制剪贴板文件后台传输的最大吞吐；自动画质模式下还会叠加视频码率 25% 的动态链路预算。"
            },
            {
              id: "viewer-reconnect-hardcoded",
              name: "断线自动重连策略",
              status: "hardcoded",
              code: "ConnectionRecovery",
              type: "硬编码策略",
              defaultVal: "强制开启 / 最多 5 次 / 120s 预算窗 / 30s 稳定重置 / 退避 1..8s",
              scope: "Viewer 连接生命周期",
              storage: "代码硬编码（不可关闭）",
              file: "src/RelaxDesk.Core/Connection/ConnectionRecovery.cs:40,50,87; ViewerWindow.SessionSetup.cs:275",
              desc: "非主动断开/非策略终止时自动尝试重连。",
              auditBucket: "hardcoded_candidate",
              suggestion: "建议开放「断线自动重连」开关及最大重试次数/超时配置。"
            }
          ]
        },
        {
          id: "viewer-audio",
          name: "系统音频与麦克风",
          children: [
            {
              id: "viewer-audio-quality",
              name: "远程系统音频质量",
              status: "gap",
              hasMultiOptions: true,
              code: "ViewerPreferences.AudioQuality (SystemAudioQuality)",
              type: "Enum (5 选 1)",
              defaultVal: "Automatic（初始 Opus 128 kbps）",
              options: [
                { value: "Automatic", label: "自动（Opus 128 kbps 起步，随 QUIC 拥塞自适应）", isDefault: true },
                { value: "DataSaver", label: "省流（Opus 64 kbps）" },
                { value: "Standard", label: "标准（Opus 128 kbps）" },
                { value: "High", label: "高品质（Opus 256 kbps）" },
                { value: "Lossless", label: "无损（48 kHz 16-bit 立体声 PCM）" }
              ],
              scope: "每台设备（仅旧版独立窗有 UI，正常设备管理器编辑页缺失！）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:44; ViewerWindow.ComputerConnection.cs:225-228,350-368",
              desc: "控制远程系统音频编码格式与比特率。",
              auditBucket: "ui_gap",
              suggestion: "🔥 高优先级遗漏：ConfigureComputerEditor 重建显示/高级面板时漏掉了 audioQuality 控件，导致普通用户完全无法在 UI 选择音质！应立即补回编辑页。"
            },
            {
              id: "viewer-audio-vol-mute",
              name: "系统音频播放音量与静音",
              status: "gap",
              hasMultiOptions: true,
              code: "AudioSession._audioVolume / _audioMuted",
              type: "离散档位 (5 档) + Boolean",
              defaultVal: "音量 100% / 未静音",
              options: [
                { value: "0% / 25% / 50% / 75% / 100%", label: "工具栏声音菜单 5 档音量（默认 100%）", isDefault: true },
                { value: "Muted: true/false", label: "静音开关（默认 false）" }
              ],
              scope: "仅当前会话内存（不持久化）",
              storage: "未持久化（每次连接重置为 100% 未静音）",
              file: "src/RelaxDesk.Viewer/Audio/AudioSession.cs:22-23,74; SessionToolbar.xaml.cs:477-482",
              desc: "控制远程系统声音在本地扬声器的输出音量。",
              auditBucket: "ui_gap",
              suggestion: "很多用户希望按设备记住「连接后默认静音」或固定音量（例如 50%），建议持久化到 ViewerPreferences。"
            },
            {
              id: "viewer-mic-prefs",
              name: "麦克风设备、增益与静音",
              status: "gap",
              hasMultiOptions: true,
              code: "MicrophoneDeviceId / MicrophoneGain / MicrophoneMuted",
              type: "设备列表 + 5 档增益 + Boolean",
              defaultVal: "系统默认麦克风 / 100% / 未静音",
              options: [
                { value: "null", label: "系统默认通信麦克风", isDefault: true },
                { value: "WASAPI Device ID", label: "本机任意可用录音设备" },
                { value: "Gain: 0/25/50/75/100%", label: "工具栏 5 档麦克风输入增益（模型支持 0.0..1.0）" }
              ],
              scope: "每台设备（仅工具栏可调，但托管会话未保存！）",
              storage: "ViewerPreferences 模型已有字段，但 MergeSessionPreferences 漏合并",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:48-50; ComputerManagerWindow.xaml.cs:393-420",
              desc: "选择重定向至受控端的本地麦克风及增益/静音状态。",
              auditBucket: "ui_gap",
              suggestion: "🔥 持久化 Bug：ComputerManagerWindow.MergeSessionPreferences 漏掉了这 3 个字段导致修改被静默丢弃；建议修复合并并在设备设置页补充入口。"
            }
          ]
        },
        {
          id: "viewer-input-toolbar",
          name: "输入、快捷键与顶部连接栏",
          children: [
            {
              id: "viewer-win-shortcuts",
              name: "Windows 系统组合键归属",
              status: "multi",
              hasMultiOptions: true,
              code: "ViewerPreferences.WindowsShortcuts (WindowsShortcutMode)",
              type: "Enum (3 选 1)",
              defaultVal: "FullScreenOnly",
              options: [
                { value: "FullScreenOnly", label: "仅在全屏时应用于远程电脑（默认）", isDefault: true },
                { value: "Local", label: "始终应用于本机" },
                { value: "Remote", label: "始终应用于远程电脑（含窗口模式）" }
              ],
              scope: "每台设备（编辑页「显示」）",
              storage: "devices.json / viewer.json",
              file: "src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs:14,24; Input/FullscreenKeyboardInput.cs:60,87-88",
              desc: "决定 Win 键、Alt+Tab、Alt+Esc、Ctrl+Esc 等系统组合键由本机还是远端处理。"
            },
            {
              id: "viewer-toolbar-state",
              name: "顶部连接栏固定、水平位置与实时 HUD 开关",
              status: "gap",
              code: "ConnectionBarPreferences.Pinned / HorizontalPosition / showStatisticsHud",
              type: "2 × Boolean + Float (0..1)",
              defaultVal: "Pinned=true, HorizontalPosition=0.5, HUD=false",
              scope: "仅当前窗口/会话内存（不持久化）",
              storage: "未持久化（关闭窗口重置）",
              file: "src/RelaxDesk.Viewer/Session/SessionToolbar.xaml.cs:23-27,519-552,710",
              desc: "控制全屏顶部悬浮条是否自动隐藏、水平停靠位置，以及是否常驻展示实时帧率/延迟 HUD。",
              auditBucket: "ui_gap",
              suggestion: "这三项是高频个人习惯（如取消固定工具栏或常开 HUD），建议持久化到全局 Viewer 偏好。"
            },
            {
              id: "viewer-hotkeys-ime",
              name: "本地会话快捷键与远程画布 IME 策略",
              status: "hardcoded",
              code: "BitmapKeyboardInput / ImmAssociateContext",
              type: "硬编码热键与输入行为",
              defaultVal: "Ctrl+Alt+Home(菜单) / Ctrl+Alt+Break(全屏) / 强制禁用画布本地 IME",
              scope: "Viewer 会话输入",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Viewer/Input/BitmapKeyboardInput.cs:94-105",
              desc: "本地保留热键不可重绑；在无 Break 键的轻薄本上切换全屏不便。",
              auditBucket: "hardcoded_candidate",
              suggestion: "建议允许自定义本地会话快捷键（特别是替代 Ctrl+Alt+Break 的全屏切换热键）。"
            },
            {
              id: "viewer-data-dir-capabilities",
              name: "数据目录路径 & 能力全量协商边界",
              status: "boundary",
              code: "SessionCapabilities.All / %LocalAppData%\\RelaxDesk",
              type: "架构固定策略",
              defaultVal: "一次审批授予全部剪贴板/文件/音频能力（不按功能裁剪）",
              scope: "全项目架构边界",
              storage: "代码固定",
              file: "src/RelaxDesk.Viewer/Transfers/FileSession.cs:14; docs/benchmarks/MSTSC-COMPARISON.md:43,51,562",
              desc: "项目明确决定不做按功能逐项授权/能力裁剪；同时全部本地数据固定在 %LocalAppData%\\RelaxDesk。",
              auditBucket: "intentional_boundary",
              suggestion: "能力全量授予属于刻意产品决策（docs/benchmarks/MSTSC-COMPARISON.md §10），不应盲目增加剪贴板/音频分项开关；但便携模式数据目录可按需单独评估。"
            }
          ]
        }
      ]
    },

    // =========================================================================
    // 域 3：Windows 受控端 (Host & HostShell)
    // =========================================================================
    {
      id: "domain-host",
      name: "3. Windows 受控端（Host & HostShell）",
      desc: "监听网络、视频上限策略、认证与会话时长限制、系统服务维护及原生采集/编码配置",
      children: [
        {
          id: "host-network",
          name: "网络监听、目录上线与穿透环境变量",
          children: [
            {
              id: "host-listen-addr-port",
              name: "监听地址与监听端口",
              status: "gap",
              hasMultiOptions: true,
              code: "HostWindow.ip (HostListenAddress) / HostWindow.port",
              type: "预设快捷选项 + 自由 IP / 端口 1..65535",
              defaultVal: "ip = \"auto\" / port = 48200",
              options: [
                { value: "auto", label: "自动双栈监听（默认）", isDefault: true },
                { value: "本机物理/虚拟网卡 IP", label: "快捷按钮选择指定单网卡 IPv4/IPv6" },
                { value: "0.0.0.0", label: "全部 IPv4 地址" },
                { value: "::", label: "全部 IPv6 地址" }
              ],
              scope: "HostShell 连接页",
              storage: "⚠️ 未持久化（重启恢复 auto + 48200）",
              file: "src/RelaxDesk.HostShell/Connection/HostWindow.xaml:218-229; HostWindow.cs:57-84,347",
              desc: "决定 Host 绑定哪个网卡与端口等待连接。",
              auditBucket: "ui_gap",
              suggestion: "修改了自定义端口或指定了 Tailscale/局域网 IP 的用户每次重启 Host 都要重填，建议持久化监听地址与端口。"
            },
            {
              id: "host-directory",
              name: "Host 目录注册与中继设置",
              status: "single",
              code: "DirectoryPreferences(host: true) / DeviceDirectoryWindow",
              type: "对象（Enabled, Origin, ServerId, UseSystemProxy, Pin）",
              defaultVal: "未启用（UseSystemProxy=true）",
              scope: "Host 全局",
              storage: "注册表 HKCU\\Software\\RelaxDesk\\DeviceDirectory (Host)",
              file: "src/RelaxDesk.Windows/Connection/DirectoryPreferences.cs:6-47",
              desc: "向自建 Rendezvous 目录服务器注册设备 ID 并在 Relay 待命。"
            },
            {
              id: "host-quic-env",
              name: "QUIC UDP 端口范围与 DSCP QoS 标记",
              status: "gap",
              code: "RELAXDESK_QUIC_PORT_RANGE / RELAXDESK_QUIC_DSCP",
              type: "环境变量（端口区间 ≤32 个 / DSCP 0..63）",
              defaultVal: "系统随机临时 UDP 端口 / 不设 DSCP",
              scope: "Host 进程环境变量（无 UI）",
              storage: "仅环境变量",
              file: "src/RelaxDesk.Host/Session/HostMediaPorts.cs:9-37; VideoHostSession.Handshake.cs:813-825",
              desc: "方便防火墙精确放行 UDP 媒体端口，及在企业/家用路由器上对视频流量打 DSCP 优先级。",
              auditBucket: "env_cli_only",
              suggestion: "防火墙严格环境下很实用，建议在 HostShell「高级网络设置」暴露 UDP 端口范围与 DSCP。"
            },
            {
              id: "host-p2p-env",
              name: "公网 TCP 候选通告 / 禁用后台 ICE / 禁用直连控制迁移",
              status: "gap",
              code: "RELAXDESK_PUBLIC_TCP_ENDPOINTS / RELAXDESK_DISABLE_BACKGROUND_ICE / RELAXDESK_DISABLE_DIRECT_CONTROL_MIGRATION",
              type: "3 × 环境变量（端点列表 + 2 布尔开关）",
              defaultVal: "未设公网端点 / 允许后台 ICE / 允许直连控制迁移",
              scope: "Host 进程环境变量（无 UI）",
              storage: "仅环境变量",
              file: "src/RelaxDesk.Host/Session/HostAdmission.cs:229; VideoHostSession.Handshake.cs:366,422",
              desc: "控制端口映射公网通告，以及是否禁止中继会话在后台探测 P2P 直连升级。",
              auditBucket: "env_cli_only",
              suggestion: "固定通过 frp/公网端口映射访问的用户常常需要配置公网候选或关闭多余的后台 ICE 探测，建议提入 Host 高级网络页。"
            }
          ]
        },
        {
          id: "host-display-policy",
          name: "共享显示与视频上限策略（VideoPolicy）",
          children: [
            {
              id: "host-selected-display",
              name: "共享显示器范围",
              status: "gap",
              hasMultiOptions: true,
              code: "HostDisplaySettings.SelectedDisplay / --display",
              type: "多选下拉（动态显示器列表）",
              defaultVal: "null（主显示器）",
              options: [
                { value: "null", label: "主显示器（默认）", isDefault: true },
                { value: "\\\\.\\DISPLAYn", label: "指定单个物理或虚拟显示器" },
                { value: "all", label: "所有显示器（并集或单屏满足像素预算时可用）" }
              ],
              scope: "HostShell 显示设置页",
              storage: "⚠️ 未持久化（重启恢复主显示器）",
              file: "src/RelaxDesk.HostShell/Settings/DisplaySettings.cs:11-53",
              desc: "限制本机只共享某一台显示器或全部显示器。",
              auditBucket: "ui_gap",
              suggestion: "多屏用户若只想固定共享副屏或全屏，每次重启 Host 都要重选，建议按显示器身份持久化。"
            },
            {
              id: "host-capture-backend",
              name: "桌面采集后端选择",
              status: "gap",
              hasMultiOptions: true,
              code: "RelaxDesk.Host 位置参数 [backend]",
              type: "CLI 多选 (3 选 1)",
              defaultVal: "HostShell 硬编码 \"auto\"（命令行无参为 dxgi）",
              options: [
                { value: "auto", label: "自动（HDR 走 WGC，SDR 优先 DXGI，失败回退 GDI）", isDefault: true },
                { value: "dxgi", label: "强制 DXGI Desktop Duplication" },
                { value: "gdi", label: "强制 GDI 兼容采集（⚠️ HostProcess.cs 当前直接拒绝 gdi！）" }
              ],
              scope: "仅 Host CLI（HostShell UI 未暴露）",
              storage: "CLI 参数（HostShell 写死 auto）",
              file: "src/RelaxDesk.Host/Program.cs:164-170; HostShell/Hosting/HostProcess.cs:52",
              desc: "在显卡驱动异常、虚拟化环境或特殊覆盖层捕获失败时手动指定采集后端。",
              auditBucket: "env_cli_only",
              suggestion: "放开 HostProcess 对 gdi 的白名单并在 Host「显示与视频」高级区增加采集后端选择（自动 / DXGI / WGC / GDI）。"
            },
            {
              id: "host-policy-limits",
              name: "Host 侧最大帧率与最大码率上限",
              status: "single",
              code: "VideoPolicy.MaximumFramesPerSecond (5..144) / MaximumBitrate (0.1..100M)",
              type: "2 × 可空整数上限",
              defaultVal: "null（不限制）",
              scope: "Host 全局策略（新会话生效，自动夹取 Viewer 请求）",
              storage: "%LOCALAPPDATA%\\RelaxDesk\\host-video-policy.json",
              file: "src/RelaxDesk.Core/Media/VideoPolicy.cs:14-34; Windows/Connection/HostVideoPolicyStore.cs",
              desc: "限制远端连接可申请的最高 FPS 与码率（独立多屏超限布局时码率按 3 槽位均分）。"
            },
            {
              id: "host-policy-height",
              name: "Host 侧最高编码分辨率上限",
              status: "multi",
              hasMultiOptions: true,
              code: "VideoPolicy.MaximumHeight",
              type: "离散多选 (5 选 1)",
              defaultVal: "null（不限制）",
              options: [
                { value: "null", label: "不限制（原分辨率）", isDefault: true },
                { value: "720", label: "720p" },
                { value: "1080", label: "1080p" },
                { value: "1440", label: "1440p" },
                { value: "2160", label: "2160p" }
              ],
              scope: "Host 全局策略",
              storage: "host-video-policy.json",
              file: "src/RelaxDesk.HostShell/Connection/HostVideoPolicySettings.cs:15-24",
              desc: "强制所有连接端编码高度不得超过此上限，无法缩放时拒绝连接。"
            },
            {
              id: "host-policy-codecs",
              name: "Host 编码路径策略开关（强软编 / 允许 4:4:4 / 允许 RGB 无损）",
              status: "single",
              code: "ForceSoftwareEncoder / AllowH264444 / AllowRgbLossless",
              type: "3 × Boolean",
              defaultVal: "ForceSoftware=false, Allow444=true, AllowRgb=true",
              scope: "Host 全局策略",
              storage: "host-video-policy.json",
              file: "src/RelaxDesk.Core/Media/VideoPolicy.cs:14-15; HostWindow.xaml:395-402",
              desc: "在核显驱动有 bug 或不想调用外部 FFmpeg / 不想承受无损高带宽时由 Host 强制管控。"
            },
            {
              id: "host-ffmpeg-env",
              name: "外部 FFmpeg 4:4:4 路径",
              status: "gap",
              code: "RELAXDESK_FFMPEG_444",
              type: "环境变量（绝对路径）",
              defaultVal: "优先 <AppDir>\\ffmpeg\\ffmpeg.exe，其次读环境变量",
              scope: "Host / Viewer 进程环境变量（无 UI）",
              storage: "仅环境变量",
              file: "src/RelaxDesk.Windows/Media/H264444Codec.cs:16,23-25",
              desc: "指定用于 H.264 4:4:4 (libx264rgb) 的 ffmpeg.exe 位置。",
              auditBucket: "env_cli_only",
              suggestion: "框架依赖包或自定义 FFmpeg 用户可在设置里浏览指定 ffmpeg.exe 路径。"
            },
            {
              id: "host-virtual-display-mode",
              name: "虚拟显示器共享模式",
              status: "multi",
              hasMultiOptions: true,
              code: "VirtualDisplaySharing (--virtual-display-guard)",
              type: "一次性会话动作 (2 选 1)",
              defaultVal: "无（常规物理屏共享）",
              options: [
                { value: "extended", label: "扩展虚拟显示器（保留物理屏，仅共享新建虚拟屏）" },
                { value: "private", label: "隐私虚拟显示器（首帧出画后临时关闭物理显示器）" }
              ],
              scope: "HostShell 会话发起动作",
              storage: "不持久化（每次须本机显式确认）",
              file: "src/RelaxDesk.HostShell/Hosting/VirtualDisplaySharing.cs:26-104",
              desc: "借助间接显示驱动创建会话专用虚拟屏，支持隐私防窥。"
            }
          ]
        },
        {
          id: "host-security",
          name: "安全准入与会话期限",
          children: [
            {
              id: "host-login-cred",
              name: "登录用户名与密码验证器",
              status: "single",
              code: "PasswordVerifier (UserName 1..64 / Password 8..128)",
              type: "字符串凭据（PBKDF2 600k 哈希存储）",
              defaultVal: "未设置（首次共享前须配置）",
              scope: "Host 全局（修改会清空全部已信任设备）",
              storage: "注册表 HKCU\\Software\\RelaxDesk\\HostLogin (Verifier)",
              file: "src/RelaxDesk.Windows/Connection/PasswordLoginSettings.cs:11-28",
              desc: "连接端登录必须校验的账号密码。"
            },
            {
              id: "host-admission-policy",
              name: "新设备准入策略",
              status: "multi",
              hasMultiOptions: true,
              code: "DeviceAdmissionPolicy (WindowsTotpPolicyStore)",
              type: "Enum (2 选 1)",
              defaultVal: "LocalApproval",
              options: [
                { value: "LocalApproval", label: "本机弹窗显式批准（默认）", isDefault: true },
                { value: "TotpForNewDevices", label: "新设备输入 6 位 TOTP 动态码免本机点击" }
              ],
              scope: "Host 全局（仅当前用户 SID ACL + DPAPI 加密）",
              storage: "注册表 HKCU\\Software\\RelaxDesk\\AdmissionV1 (Policy)",
              file: "src/RelaxDesk.Windows/Connection/WindowsTotpPolicyStore.cs:13-60; Core/Connection/TotpAdmission.cs:7-11",
              desc: "决定陌生设备在密码通过后如何完成二次准入授权。"
            },
            {
              id: "host-trusted-devices",
              name: "受信任设备白名单",
              status: "single",
              code: "DeviceTrustStore / RememberDevice",
              type: "列表（≤32 台，含 Fingerprint / Address / Platform）",
              defaultVal: "[]（每次批准弹窗 RememberDevice 默认 false）",
              scope: "Host 全局",
              storage: "%LOCALAPPDATA%\\RelaxDesk\\device-trust-v6.json",
              file: "src/RelaxDesk.Core/Connection/DeviceTrustStore.cs:6-131; HostShell/Settings/DeviceTrustUi.cs",
              desc: "记录已信任 Viewer 公钥指纹，允许免重复审批与显式单会话接管。"
            },
            {
              id: "host-session-limits",
              name: "单次会话最大时长与输入空闲超时",
              status: "single",
              code: "HostSessionLimits.MaximumMinutes / IdleMinutes (Env 优先)",
              type: "2 × 范围整数（0..1440 分钟，0=关闭）",
              defaultVal: "0（不限制）",
              scope: "Host 全局（RELAXDESK_MAX/IDLE_SESSION_MINUTES 优先级高于 JSON）",
              storage: "%LOCALAPPDATA%\\RelaxDesk\\host-session-limits.json",
              file: "src/RelaxDesk.Windows/Connection/HostSessionLimitsStore.cs:6-55; Host/Session/HostSessionDuration.cs:43-58",
              desc: "到期后主动断开并阻止 Viewer 自动重连，支持长时间无人值守风险控制。"
            },
            {
              id: "host-privacy-hotkeys-ratelimits",
              name: "本机键鼠暂停时长、紧急热键与准入限流/超时",
              status: "hardcoded",
              code: "LocalInputPause / SharingStopShortcut / HostAdmission",
              type: "硬编码安全参数与热键",
              defaultVal: "锁键鼠 60s(F11/F12) / 停共享 Ctrl+Alt+Shift+Esc / 同意超时 60s / TOTP 5次锁300s",
              scope: "Host 安全与隐私控制",
              storage: "代码硬编码",
              file: "src/RelaxDesk.HostShell/Connection/LocalInputPause.cs:12-66; Host/Session/HostAdmission.cs",
              desc: "包含屏蔽物理键鼠的固定 60 秒上限、不可改的全局热键、以及各阶段准入限流与超时。",
              auditBucket: "hardcoded_candidate",
              suggestion: "全局热键可能与 IDE/游戏快捷键冲突，建议允许自定义停止共享快捷键；本机键鼠暂停时长也可评估开放 30s~300s 区间。"
            }
          ]
        },
        {
          id: "host-service-files",
          name: "系统服务、文件根目录与驱动",
          children: [
            {
              id: "host-use-service",
              name: "启用系统服务代理（UAC/锁屏输入）",
              status: "gap",
              code: "ServiceCoordination.ServiceRequired / RELAXDESK_SERVICE_INPUT",
              type: "Boolean（--service-agent 启动自动置 true）",
              defaultVal: "false",
              scope: "HostShell 系统设置页",
              storage: "⚠️ 未持久化（非 --service-agent 手动打开时重置为 false）",
              file: "src/RelaxDesk.HostShell/Services/ServiceCoordination.cs:50-61; HostProcess.cs:56-57",
              desc: "开启后通过 RelaxDeskBroker 系统服务提供 UAC 安全桌面采集与高权限输入注入。",
              auditBucket: "ui_gap",
              suggestion: "已安装系统服务的用户手动打开 HostShell 时需要重新勾选「使用系统服务」，建议持久化该勾选状态。"
            },
            {
              id: "host-service-startup",
              name: "系统服务 Windows 启动类型",
              status: "multi",
              hasMultiOptions: true,
              code: "ServiceSettingsView.Startup (--automatic / --manual)",
              type: "多选下拉 (3 选 1)",
              defaultVal: "0（保持当前策略；全新安装默认手动）",
              options: [
                { value: "null", label: "保持当前策略（默认）", isDefault: true },
                { value: "false (--manual)", label: "手动启动 (SCM Startup = 3)" },
                { value: "true (--automatic)", label: "开机自动启动 (SCM Startup = 2)" }
              ],
              scope: "机器级 Windows SCM 服务配置",
              storage: "Windows Service Control Manager",
              file: "src/RelaxDesk.HostShell/Services/ServiceSettingsView.xaml:44-52; ServiceSetupBackend.cs:9-20",
              desc: "安装或维护 RelaxDeskBroker 系统服务时的启动类型。"
            },
            {
              id: "host-locked-console",
              name: "无人值守锁屏控制台访问授权",
              status: "single",
              code: "LockedAccessDevice (--set-locked-console-access)",
              type: "单选受信任设备 + TLS Pin（或禁用）",
              defaultVal: "禁用",
              scope: "机器级服务策略",
              storage: "%ProgramFiles%\\RelaxDesk\\Broker\\broker-install.json",
              file: "src/RelaxDesk.HostShell/Services/ServiceSetupUi.cs:75-130; Session/Deployment/ServiceDeploymentFiles.cs:179-220",
              desc: "指定唯一一台受信任设备允许在锁屏控制台或断连 RDP 场景下通过服务接入。"
            },
            {
              id: "host-file-root",
              name: "文件传输/暂存根目录",
              status: "gap",
              code: "--file-root / HostWindow.SelectFileRoot",
              type: "本地目录路径",
              defaultVal: "%LOCALAPPDATA%\\RelaxDesk\\Transfers",
              scope: "Host CLI 与后端已支持，HostShell UI 未暴露！",
              storage: "仅 CLI 参数",
              file: "src/RelaxDesk.Host/Program.cs:400; HostShell/Transfers/HostFilePermissions.cs:24-35",
              desc: "指定剪贴板/文件传输使用的根目录位置。",
              auditBucket: "ui_gap",
              suggestion: "HostShell 后台已有 SelectFileRoot 方法，只需在设置页放一个目录选择器并持久化即可避免占满 C 盘。"
            }
          ]
        },
        {
          id: "host-native-hardcoded",
          name: "原生图形、HDR 与编码器内部默认项",
          children: [
            {
              id: "host-hdr-tonemap",
              name: "HDR 自动 WGC 采集与 scRGB→SDR 色调映射",
              status: "hardcoded",
              code: "hdr_capture.cpp / desktop_color.cpp",
              type: "硬编码图形管线策略",
              defaultVal: "自动切 WGC FP16 / 2帧池 / shoulder=0.8, headroom=0.2 / 每1000ms重检",
              scope: "Host Native 采集层",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Native/hdr_capture.cpp; desktop_color.cpp",
              desc: "检测到 HDR 显示器时强制走 WGC FP16 并按固定曲线映射至 SDR。",
              auditBucket: "hardcoded_candidate",
              suggestion: "不同 HDR 显示器白点/偏好各异，未来可考虑提供 SDR 亮度/色调映射模式或强制 SDR 采集开关。"
            },
            {
              id: "host-codec-internals",
              name: "MF H.264/HEVC 与 FFmpeg 4:4:4 内部编码参数",
              status: "hardcoded",
              code: "codec_encoder.cpp / H264444Codec.cs",
              type: "硬编码编码参数",
              defaultVal: "MF: NV12 BT.709, B帧=0, High→Main, 默认GOP 3s(TCP 30s), CQ默认QP=24; 4:4:4: crf=11, superfast, 2/4/6线程",
              scope: "Host Native & Managed 编码层",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Native/codec_encoder.cpp; Windows/Media/H264444Codec.cs:141-160",
              desc: "4:4:4 的 CRF 11、preset 和线程数目前全部固定，用户无法在画质清晰度与 CPU 占用间微调。",
              auditBucket: "hardcoded_candidate",
              suggestion: "4:4:4 场景吃 CPU 且码率高，建议开放 4:4:4 的 CRF 档位（如 11/15/18）或编码速度 preset 及线程数上限。"
            }
          ]
        }
      ]
    },

    // =========================================================================
    // 域 4：Android 连接端 (RelaxDesk.Android)
    // =========================================================================
    {
      id: "domain-android",
      name: "4. Android 连接端（RelaxDesk.Android）",
      desc: "分散在 5 组 SharedPreferences 的全局设置、每主机配置、非持久化会话状态与跨端差距",
      children: [
        {
          id: "android-global",
          name: "全局设置（SettingsActivity）",
          children: [
            {
              id: "android-locale",
              name: "Android 界面语言",
              status: "multi",
              hasMultiOptions: true,
              code: "AndroidStrings / key=\"locale\"",
              type: "离散多选 (5 选 1)",
              defaultVal: "按系统 Locale 自动映射（回退 en）",
              options: [
                { value: "zh-CN", label: "简体中文" },
                { value: "en", label: "English", isDefault: true },
                { value: "ja", label: "日本語" },
                { value: "fr", label: "Français" },
                { value: "es", label: "Español" }
              ],
              scope: "Android 全局",
              storage: "SharedPreferences(\"relaxdesk_settings_v1\")",
              file: "src/RelaxDesk.Android/Localization/AndroidStrings.cs:13-69; SettingsActivity.cs:195-209",
              desc: "切换 Android 客户端界面语言。"
            },
            {
              id: "android-theme",
              name: "Android 外观主题",
              status: "multi",
              hasMultiOptions: true,
              code: "AppThemeMode / key=\"theme_mode\"",
              type: "Enum (5 选 1)",
              defaultVal: "System（跟随系统）",
              options: [
                { value: "System", label: "跟随系统深浅色（默认）", isDefault: true },
                { value: "Light", label: "浅色" },
                { value: "Dark", label: "深色" },
                { value: "Forest", label: "林间绿" },
                { value: "Peach", label: "蜜桃粉" }
              ],
              scope: "Android 全局",
              storage: "SharedPreferences(\"relaxdesk_settings_v1\")",
              file: "src/RelaxDesk.Android/Theme/AndroidTheme.cs:11-18,95-150",
              desc: "比桌面端多出 System（跟随系统）选项。"
            },
            {
              id: "android-picture-mode",
              name: "Android 画面模式（标准 vs 原画 RGB 无损）",
              status: "multi",
              hasMultiOptions: true,
              code: "OriginalPicturePreference / key=\"rgb_lossless\"",
              type: "Boolean（UI 单选 2 选 1）",
              defaultVal: "false（标准）",
              options: [
                { value: "false", label: "标准（硬件 H.264/HEVC 自动协商）", isDefault: true },
                { value: "true", label: "原画（RGB 像素无损 Deflate + 分块/差分，禁用缩放与自适应）" }
              ],
              scope: "Android 全局（下次连接生效）",
              storage: "SharedPreferences(\"relaxdesk_video_v1\")",
              file: "src/RelaxDesk.Android/Storage/OriginalPicturePreference.cs:5-23",
              desc: "仅提供 2 种画面模式；不支持手动强制 H.264/HEVC，也不支持 H.264 4:4:4。"
            },
            {
              id: "android-transport",
              name: "Android 视频传输模式",
              status: "multi",
              hasMultiOptions: true,
              code: "VideoTransportPreference / key=\"video_transport\"",
              type: "Enum NetworkMode (3 选 1)",
              defaultVal: "Auto",
              options: [
                { value: "auto", label: "自动（推荐：优先 QUIC/UDP，自动回退 TCP）", isDefault: true },
                { value: "tcp", label: "仅 TCP" },
                { value: "udp", label: "仅 UDP（无原生 QUIC 运行时则拒绝保存）" }
              ],
              scope: "Android 全局（下次连接生效）",
              storage: "SharedPreferences(\"relaxdesk_video_v1\")",
              file: "src/RelaxDesk.Android/Storage/VideoTransportPreference.cs:6-28",
              desc: "控制 Android 视频通道的传输协议偏好。"
            },
            {
              id: "android-audio-quality",
              name: "Android 系统音频质量",
              status: "multi",
              hasMultiOptions: true,
              code: "AudioQualityPreference / key=\"system_audio_quality\"",
              type: "Enum SystemAudioQuality (5 选 1)",
              defaultVal: "0 (Automatic)",
              options: [
                { value: "0: Automatic", label: "自动（Opus 128 kbps 动态）", isDefault: true },
                { value: "1: DataSaver", label: "节省流量（Opus 64 kbps）" },
                { value: "2: Standard", label: "标准（Opus 128 kbps）" },
                { value: "3: High", label: "高品质（Opus 256 kbps）" },
                { value: "4: Lossless", label: "无损 PCM (48kHz 立体声)" }
              ],
              scope: "Android 全局（下次连接生效）",
              storage: "SharedPreferences(\"relaxdesk_settings_v1\")",
              file: "src/RelaxDesk.Android/Storage/AudioQualityPreference.cs:6-25",
              desc: "与 Windows 共享同一 Core 枚举（但 Android 已在设置页暴露，Windows 编辑页反而遗漏！）。"
            },
            {
              id: "android-diag-log",
              name: "Android 诊断日志开关",
              status: "single",
              code: "DiagnosticLogPreference / key=\"diagnostic_logging\"",
              type: "Boolean",
              defaultVal: "false",
              scope: "Android 全局",
              storage: "SharedPreferences(\"relaxdesk_settings_v1\")",
              file: "src/RelaxDesk.Android/Storage/DiagnosticLogPreference.cs:5-27",
              desc: "控制 Logcat 8 个 RelaxDesk* 诊断 Tag 的输出。"
            }
          ]
        },
        {
          id: "android-session-persisted",
          name: "会话弹窗修改的全局画质与输入偏好",
          children: [
            {
              id: "android-fps",
              name: "Android 视频帧率上限",
              status: "multi",
              hasMultiOptions: true,
              code: "AndroidVideoPreferences.FramesPerSecond / key=\"fps\"",
              type: "离散预设下拉 (10 选 1)",
              defaultVal: "30 FPS",
              options: [
                { value: "5 / 10 / 15 / 24", label: "低帧率省流档位（比 Windows 更细）" },
                { value: "30", label: "30 FPS（默认）", isDefault: true },
                { value: "45 / 60", label: "中高速流畅档位" },
                { value: "90 / 120 / 144", label: "高刷屏档位" }
              ],
              scope: "Android 全局（跨主机共享，实时热更新）",
              storage: "SharedPreferences(\"relaxdesk_video_v1\")",
              file: "src/RelaxDesk.Android.Media/AndroidVideoSettings.cs:6-13; RemoteSessionActivity.Ui.cs:19",
              desc: "Android 比 Windows 多了 5/10/24/45/90 档，但不按主机隔离。"
            },
            {
              id: "android-bitrate",
              name: "Android 视频目标码率",
              status: "multi",
              hasMultiOptions: true,
              code: "AndroidVideoPreferences.Bitrate / key=\"bitrate\"",
              type: "离散预设下拉 (14 选 1)",
              defaultVal: "8 Mbps",
              options: [
                { value: "0.1 / 0.25 / 0.5 / 1 / 2 / 4 / 6 Mbps", label: "弱网与常规档位" },
                { value: "8 Mbps", label: "8 Mbps（默认）", isDefault: true },
                { value: "12 / 16 / 20 / 30 / 50 / 100 Mbps", label: "高清与局域网高码率档位" }
              ],
              scope: "Android 全局（实时热更新）",
              storage: "SharedPreferences(\"relaxdesk_video_v1\")",
              file: "src/RelaxDesk.Android/RemoteSessionActivity.Ui.cs:20,429-437",
              desc: "提供比 Windows 更细密的 14 档码率预设。"
            },
            {
              id: "android-max-height",
              name: "Android 视频分辨率上限",
              status: "multi",
              hasMultiOptions: true,
              code: "AndroidVideoPreferences.MaximumHeight / key=\"maximum_height\"",
              type: "离散多选 (5 选 1)",
              defaultVal: "null (存 0，原始分辨率)",
              options: [
                { value: "0 (null)", label: "原始分辨率", isDefault: true },
                { value: "2160", label: "4K (2160p)" },
                { value: "1440", label: "1440p" },
                { value: "1080", label: "1080p" },
                { value: "720", label: "720p" }
              ],
              scope: "Android 全局（实时热更新）",
              storage: "SharedPreferences(\"relaxdesk_video_v1\")",
              file: "src/RelaxDesk.Android/RemoteSessionActivity.Ui.cs:21,439-455",
              desc: "当 Host 支持视频缩放时可选。"
            },
            {
              id: "android-auto-quality",
              name: "Android 自动调节画质 & 弱网自动降分辨率",
              status: "single",
              code: "Automatic / AllowResolutionReduction",
              type: "2 × Boolean",
              defaultVal: "均为 false（与 Windows OfficeDefaults=true 不同！）",
              scope: "Android 全局",
              storage: "SharedPreferences(\"relaxdesk_video_v1\")",
              file: "src/RelaxDesk.Android.Media/AndroidVideoSettings.cs:6-7",
              desc: "控制动态码率/帧率与弱网降分辨率（注意默认值与桌面端不一致）。"
            },
            {
              id: "android-touchpad-sens",
              name: "触控板灵敏度",
              status: "single",
              code: "touchpadSensitivity / key=\"sensitivity\"",
              type: "Float 滑块（0.50 ~ 3.00，步长 0.01）",
              defaultVal: "1.35",
              scope: "Android 全局",
              storage: "SharedPreferences(\"relaxdesk_input_v1\")",
              file: "src/RelaxDesk.Android/RemoteSessionActivity.cs:56,155-158; Ui.cs:354-360",
              desc: "调节触控板相对移动模式下的指针位移倍率。"
            },
            {
              id: "android-traffic-unit",
              name: "HUD 流量速率单位",
              status: "multi",
              hasMultiOptions: true,
              code: "showTrafficInBytes / key=\"traffic_rate_bytes\"",
              type: "Boolean（UI 2 选 1）",
              defaultVal: "false (kb/s · Mb/s)",
              options: [
                { value: "false", label: "比特速率（kb/s · Mb/s）", isDefault: true },
                { value: "true", label: "字节速率（KB/s · MB/s）" }
              ],
              scope: "Android 全局",
              storage: "SharedPreferences(\"relaxdesk_input_v1\")",
              file: "src/RelaxDesk.Android/RemoteSessionActivity.Ui.cs:23,361-366",
              desc: "切换左上角 HUD 上下行流量显示单位。"
            }
          ]
        },
        {
          id: "android-per-host",
          name: "每主机连接配置（SavedHostEntry，≤32 台）",
          children: [
            {
              id: "android-host-basic",
              name: "主机地址/端口/凭据/备用端点/目录别名",
              status: "single",
              code: "SavedHostEntry (Format 3) + PasswordStore",
              type: "JSON 对象（13 字段）+ Keystore AES-256-GCM 密码库",
              defaultVal: "Port=48200；Keystore 不可用时弹窗让用户选明文或不保存",
              scope: "每台主机（≤32 台）",
              storage: "SharedPreferences(\"relaxdesk_hosts_v2\" / \"relaxdesk_creds_v1\") + AndroidKeyStore",
              file: "src/RelaxDesk.Android/Storage/SavedHostDocument.cs:8-94; PasswordStore.cs:17-151",
              desc: "支持直连、Relay、最多 15 个备用地址与 15 个额外目录别名。"
            },
            {
              id: "android-path-pref",
              name: "Android 连接路径策略",
              status: "multi",
              hasMultiOptions: true,
              code: "SavedHostEntry.PathPreference (ConnectionPathPreference)",
              type: "Enum (4 选 1)",
              defaultVal: "Automatic",
              options: [
                { value: "Automatic", label: "自动", isDefault: true },
                { value: "DirectOnly", label: "仅直连" },
                { value: "RelayOnly", label: "仅 Relay（仅 Relay 主机可选）" },
                { value: "SpecifiedDirect", label: "指定直连地址（RequiredDirectEndpoint）" }
              ],
              scope: "每台主机",
              storage: "relaxdesk_hosts_v2",
              file: "src/RelaxDesk.Android/Storage/SavedHostDocument.cs:15-16",
              desc: "与 Windows Viewer 对齐的每主机选路策略。"
            },
            {
              id: "android-stun-host",
              name: "自定义 STUN 服务器主机",
              status: "single",
              code: "SavedHostEntry.StunHost",
              type: "可选字符串（≤253 字符，主机名或 IP）",
              defaultVal: "null",
              scope: "每台主机（Android 已在 UI 暴露，桌面端反而仅环境变量！）",
              storage: "relaxdesk_hosts_v2",
              file: "src/RelaxDesk.Android/Storage/SavedHostDocument.cs:13; DirectoryDialog.cs",
              desc: "覆盖 ICE P2P 打洞使用的 STUN 服务器地址。"
            }
          ]
        },
        {
          id: "android-runtime-gaps",
          name: "会话运行时项（不持久化）与硬编码差距",
          children: [
            {
              id: "android-runtime-unpersisted",
              name: "视口适应模式 / 触控模式 / HUD 开关 / 音频静音",
              status: "gap",
              hasMultiOptions: true,
              code: "ViewportDisplayMode / touchpadMode / showHud / audioMuted",
              type: "Enum (3 选 1) + 3 × Boolean",
              defaultVal: "Fit / 触控板=true / HUD=true / 静音=false",
              options: [
                { value: "ViewportDisplayMode: Fit", label: "适应屏幕（默认）", isDefault: true },
                { value: "ViewportDisplayMode: Fill", label: "填充裁剪" },
                { value: "ViewportDisplayMode: NativePixels", label: "1:1 视频原始像素" },
                { value: "touchpadMode: true / false", label: "触控板相对移动（默认） vs 直触拖动" }
              ],
              scope: "仅 Android 会话运行时（每次进会话全部重置！）",
              storage: "未持久化",
              file: "src/RelaxDesk.Android/RemoteSessionActivity.cs:91-94; Android.Media/ViewportMapper.cs:3",
              desc: "包含默认开启的左上角 HUD 浮窗、触控板模式与画面适应方式，全部在退出会话后丢失。",
              auditBucket: "ui_gap",
              suggestion: "每次进会话都强制弹出 HUD、重置触控模式与画面适应方式会打断高频用户，建议全部持久化到 relaxdesk_input_v1。"
            },
            {
              id: "android-hardcoded-limits",
              name: "Android 硬编码：仅硬件解码 / 512KB/s 文件上传 / 固定横屏 / 手势时长",
              status: "hardcoded",
              code: "LiveVideoDecoder / SessionTransfers / TouchGestureState / RemoteSessionActivity",
              type: "多处硬编码策略",
              defaultVal: "强制硬解 / 上传限 512 KB/s 且禁续传 / 强制横屏 SensorLandscape / 长按 450ms",
              scope: "Android 媒体、传输与输入",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Android/Media/LiveVideoDecoder.cs:68; Networking/SessionTransfers.cs:67; TouchGestureState.cs:6-7",
              desc: "不支持软件解码回退、不支持手动选 H.264/HEVC、不支持体验档位、文件仅 512 KB/s 单向上传、画质配置不按主机隔离。",
              auditBucket: "hardcoded_candidate",
              suggestion: "建议优先开放：① 文件上传限速与断点续传；② 强制 H.264/HEVC 与软件解码回退；③ 竖屏/自动旋转选择；④ 按主机保存画质偏好。"
            }
          ]
        }
      ]
    },

    // =========================================================================
    // 域 5：目录与中继服务端 (RelaxDesk.Rendezvous)
    // =========================================================================
    {
      id: "domain-rendezvous",
      name: "5. 目录与中继服务端（RelaxDesk.Rendezvous）",
      desc: "ASP.NET Core 自建设备目录与透明中继服务器的 IConfiguration 配置及硬编码限流",
      children: [
        {
          id: "rendezvous-configurable",
          name: "可配置项（appsettings / 环境变量 / CLI）",
          children: [
            {
              id: "rdv-db-urls",
              name: "SQLite 数据库路径与监听地址",
              status: "single",
              code: "Directory:Database / ASPNETCORE_URLS",
              type: "路径 + URL",
              defaultVal: "rendezvous.db / Docker 默认 https://0.0.0.0:8443",
              scope: "Rendezvous 服务端全局",
              storage: "IConfiguration（Env / appsettings / CLI）",
              file: "src/RelaxDesk.Rendezvous/Program.cs:14,22; packaging/relay/Dockerfile",
              desc: "指定设备登记与撤销数据库路径及 HTTPS 绑定地址。"
            },
            {
              id: "rdv-relay-limits",
              name: "中继流量、配额、超时与并发限制（8 项）",
              status: "single",
              code: "Relay:{BytesPerSecond, ChannelByteLimit, IdleSeconds, PairTimeoutSeconds, MaxHosts, MaxSessions, MaxSessionsPerHost, MaxPendingChannels}",
              type: "8 × 强校验数值范围",
              defaultVal: "8 MiB/s | 16 GiB | 3600s | 12s | 128 Host | 128 会话 | 4/Host | 256 待配对",
              scope: "Rendezvous 中继服务器全局",
              storage: "IConfiguration（超范围直接启动失败）",
              file: "src/RelaxDesk.Rendezvous/RelayLimits.cs:3-20",
              desc: "精确限制单通道令牌桶带宽(64K..64M)、总流量配额(64K..1TiB)、空闲超时(30..86400s)、配对超时(1..12s)与各级并发上限。"
            }
          ]
        },
        {
          id: "rendezvous-hardcoded",
          name: "服务端硬编码限流与租约",
          children: [
            {
              id: "rdv-server-limits",
              name: "Kestrel、HTTP RateLimiter 与目录租约常量",
              status: "hardcoded",
              code: "Program.cs / DeviceDirectory / DeviceRegistry / RelayBroker",
              type: "硬编码服务端限制",
              defaultVal: "请求体4KiB / 512连接 / 全局256req/s / IP桶64req/s / 10万设备 / 租约90s / WS保活20s",
              scope: "Rendezvous 服务端内部",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Rendezvous/Program.cs:18-41; DeviceDirectory.cs:9-11; RelayBroker.cs:15,49",
              desc: "无法通过配置文件调整反向代理/高并发场景下的 HTTP 限流或设备在线租约时长。",
              auditBucket: "hardcoded_candidate",
              suggestion: "自建大型中继节点时，可评估将 RateLimiter 阈值、MaxConcurrentConnections 与 LeaseLifetime 纳入 appsettings。"
            }
          ]
        }
      ]
    },

    // =========================================================================
    // 域 6：核心传输、ICE 与系统服务 (Core / Service / ElevatedInput)
    // =========================================================================
    {
      id: "domain-core-service",
      name: "6. 核心传输、ICE 与系统服务",
      desc: "P2P ICE/STUN 环境变量、系统服务 CLI 参数与核心协议/传输内部常量",
      children: [
        {
          id: "core-ice-env",
          name: "P2P ICE / STUN 环境变量",
          children: [
            {
              id: "core-stun-env",
              name: "STUN 主/备服务器、端口与 libjuice 路径",
              status: "gap",
              code: "RELAXDESK_STUN_HOST / RELAXDESK_STUN_FALLBACK_HOSTS / RELAXDESK_STUN_PORT / RELAXDESK_ICE_LIBRARY",
              type: "4 × 环境变量（主地址 + ≤4 备选轮询 + 端口 1..65535 + 库路径）",
              defaultVal: "无默认 STUN / 端口 3478 / 自动加载同目录 juice.dll",
              scope: "Core P2P 打洞层（桌面无 UI，Android 已支持 StunHost）",
              storage: "仅进程环境变量",
              file: "src/RelaxDesk.Core/Transport/LibjuiceIceVideoPath.cs:18-21,105-133",
              desc: "配置 P2P UDP 打洞所用的自建/公共 STUN 服务器。",
              auditBucket: "env_cli_only",
              suggestion: "Android 已经给每台主机做了 StunHost UI 输入框，建议 Windows Host 与 Viewer 也同步在目录/网络设置中暴露 STUN 配置。"
            }
          ]
        },
        {
          id: "core-service-cli",
          name: "系统服务与提权组件 CLI",
          children: [
            {
              id: "service-cli-modes",
              name: "RelaxDesk.Service 维护与 RDP 探测选项",
              status: "multi",
              hasMultiOptions: true,
              code: "--automatic|--manual / --placement offscreen|hidden / --timeout 5..300 / --interval 500..30000",
              type: "CLI 互斥开关与数值范围",
              defaultVal: "全新安装手动 / placement=offscreen / timeout=30s / interval=2000ms",
              options: [
                { value: "--automatic / --manual", label: "服务启动类型（自动 vs 手动）" },
                { value: "--show-result / --show-issues", label: "安装结果弹窗策略" },
                { value: "--placement: offscreen | hidden", label: "RDP 回环窗口放置模式（默认 offscreen）", isDefault: true }
              ],
              scope: "Service 安装、部署与 RDP 回环探测",
              storage: "CLI 参数 + broker-install.json",
              file: "src/RelaxDesk.Service/Setup/SetupCommands.cs:10-33; Rdp/RdpLoopbackProbe.cs:443-463",
              desc: "管理系统服务部署、锁屏控制台策略与断连会话回环附着验证。"
            },
            {
              id: "elevated-input-modes",
              name: "RelaxDesk.ElevatedInput 运行角色模式",
              status: "multi",
              hasMultiOptions: true,
              code: "无前缀 | --service-input | --locked-console-input (+ --local-consent)",
              type: "CLI 模式 (3 选 1)",
              defaultVal: "默认普通管理员提权输入 Worker",
              options: [
                { value: "（默认）", label: "管理员提权输入 Worker（仅转发输入）", isDefault: true },
                { value: "--service-input", label: "SYSTEM 服务桌面 Worker（支持 UAC 安全桌面采集与输入）" },
                { value: "--locked-console-input", label: "SYSTEM 锁屏控制台 Worker（支持锁屏采集与登录输入）" }
              ],
              scope: "内部提权辅助进程",
              storage: "由 Host/Service 按权限边界传入 CLI",
              file: "src/RelaxDesk.ElevatedInput/Program.cs:10-16; Session/AdminInput/AdminInputLaunchRequest.cs:8-39",
              desc: "严格隔离不同桌面权限上下文，不混淆提权边界。"
            }
          ]
        },
        {
          id: "core-protocol-hardcoded",
          name: "核心协议、传输与加密硬编码常量",
          children: [
            {
              id: "core-transport-timeouts",
              name: "传输超时、QUIC 回退与 MsQuic 固定参数",
              status: "hardcoded",
              code: "SessionControl / ControlPathRace / QuicReturnPathWatch / DatagramVideoChannel / quic_datagrams.cpp",
              type: "硬编码网络常量",
              defaultVal: "控制静默20s / Relay延迟550ms / QUIC静默3s / 队列满180ms切TCP / Datagram 1200B / KeepAlive 1.5s",
              scope: "Core & Native 传输层",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Core/Protocol/SessionControl.cs:5; Transport/ControlPathRace.cs:11-12; Native/quic_datagrams.cpp",
              desc: "决定弱网下 QUIC→TCP 切换灵敏度、控制静默断开时限与直连/中继竞速等待。",
              auditBucket: "hardcoded_candidate",
              suggestion: "弱网或高抖动蜂窝网络下 180ms/3s 可能过于敏感，可评估引入「标准 / 弱网高容忍」传输预设。"
            },
            {
              id: "core-audio-sync-hardcoded",
              name: "音画同步阈值、抖动缓冲与虚拟麦克风隔离门控",
              status: "hardcoded",
              code: "AudioPlaybackClock / OpusAudioDatagrams / BrokerMicrophoneGrant",
              type: "硬编码音频常量 + 安全门控",
              defaultVal: "48kHz / 超前>50ms等, 落后>150ms丢 / 漂移±2000ppm / ReaderIsolationVerified=false",
              scope: "Core 音频与 Broker 授权",
              storage: "代码硬编码",
              file: "src/RelaxDesk.Core/Audio/AudioPlaybackClock.cs:47-48; Session/Broker/BrokerMicrophoneGrant.cs:16",
              desc: "固定音频基准参数；内核虚拟麦克风生产授权当前受 ReaderIsolationVerified=false 硬门控。",
              auditBucket: "intentional_boundary",
              suggestion: "ReaderIsolationVerified 属于安全验收门控，需待驱动读端隔离验证通过后再放开，不应做成用户开关。"
            },
            {
              id: "core-crypto-hardcoded",
              name: "TLS 1.2/1.3、PBKDF2 600k、RSA-3072、P-256 与 30 天凭证",
              status: "boundary",
              code: "SessionCertificate / PasswordLogin / SessionAdmission / TotpAdmission",
              type: "安全基线常量",
              defaultVal: "强制 TLS1.2/1.3 / PBKDF2 600,000次 / RSA-3072 / ECDSA P-256 / 设备凭证 30天",
              scope: "全项目安全底线",
              storage: "代码固定",
              file: "src/RelaxDesk.Core/Connection/PasswordLogin.cs:10; SessionAdmission.cs:89-91; SessionCertificate.cs:20-22",
              desc: "禁止明文回退与弱加密的强制安全基线。",
              auditBucket: "intentional_boundary",
              suggestion: "加密算法与强制 TLS 属于安全底线，不应降级开放；仅「设备信任凭证有效期（30天）」未来可按需考虑是否允许管理员缩短。"
            }
          ]
        }
      ]
    },

    // =========================================================================
    // 域 7：构建、打包与安装脚本 (Build & Packaging)
    // =========================================================================
    {
      id: "domain-packaging",
      name: "7. 构建、打包与安装脚本",
      desc: "Windows 角色包、RelaxPack/Inno 安装器、登录自启脚本与 Android APK 原生构建选项",
      children: [
        {
          id: "pkg-windows",
          name: "Windows 角色包与安装器",
          children: [
            {
              id: "pkg-runtime-tls",
              name: "角色包运行时模式 & MsQuic TLS 后端",
              status: "multi",
              hasMultiOptions: true,
              code: "package-roles.ps1 (-SelfContained / -MsQuicOpenSslPackage | -MsQuicSchannelPackage)",
              type: "Boolean + 互斥二选一",
              defaultVal: "默认框架依赖（Framework-Dependent）",
              options: [
                { value: "Framework-Dependent", label: "默认：.NET 11 框架依赖包（体积极小）", isDefault: true },
                { value: "-SelfContained", label: "自包含包（仅明确需要时启用）" },
                { value: "MsQuic: OpenSSL vs Schannel", label: "选择 MsQuic 打包使用的 TLS 后端" }
              ],
              scope: "打包构建脚本",
              storage: "CLI 参数",
              file: "scripts/package-roles.ps1",
              desc: "控制 Windows Host/Viewer 角色 ZIP 的运行时与原生库组成。"
            },
            {
              id: "pkg-installer-options",
              name: "安装器后端、压缩算法与运行别名",
              status: "multi",
              hasMultiOptions: true,
              code: "package-installers.ps1 / Build-RoleCandidates.ps1 (-Compression / -ViewerRunAlias / -UseInno)",
              type: "多组离散多选",
              defaultVal: "RelaxPack + optimal + relaxpack-rdesk.exe (标准包用 rdesk.exe)",
              options: [
                { value: "Backend: RelaxPack | -UseInno", label: "标准 RelaxPack（默认）或 Inno Setup 7.1.1", isDefault: true },
                { value: "Compression (6选1)", label: "optimal（默认）| fastest | smallestSize | solidBrotli | solidBrotliDedup | none" },
                { value: "ViewerRunAlias (2选1)", label: "relaxpack-rdesk.exe | rdesk.exe" },
                { value: "Inno Role (3选1)", label: "用户级 Host | 机器级 MachineHost(带虚拟麦驱动) | 用户级 Viewer" }
              ],
              scope: "EXE 安装器构建脚本",
              storage: "CLI 参数 & .iss 预处理器宏",
              file: "scripts/package-installers.ps1; packaging/relaxpack/Build-RoleCandidates.ps1:29-48; packaging/installer/RelaxDesk.iss",
              desc: "控制独立 EXE 安装包生成方式、压缩率、桌面快捷方式与代码签名。"
            },
            {
              id: "pkg-logon-startup",
              name: "便携安装脚本登录自启策略",
              status: "multi",
              hasMultiOptions: true,
              code: "Install-RelaxDesk.ps1 -LogonStartup",
              type: "多选参数 (4 选 1)",
              defaultVal: "Keep",
              options: [
                { value: "Keep", label: "保持现有登录自启设置（默认）", isDefault: true },
                { value: "Disabled", label: "禁用登录自启" },
                { value: "Window", label: "登录后启动普通 HostShell 窗口 (--logon)" },
                { value: "ServiceWindow", label: "登录后以系统服务代理模式启动 (--logon --service-agent)" }
              ],
              scope: "脚本化部署安装",
              storage: "Windows 登录启动项 / 计划任务",
              file: "scripts/Install-RelaxDesk.ps1",
              desc: "为便携部署配置用户登录后的 Host 自启动方式。"
            }
          ]
        },
        {
          id: "pkg-android",
          name: "Android APK 与原生库构建",
          children: [
            {
              id: "pkg-android-build",
              name: "Android 目标 ABI 与原生组件门控",
              status: "multi",
              hasMultiOptions: true,
              code: "Abi (arm64-v8a|x86_64) / RelaxDeskRequireIce / RelaxDeskRequireOpus / SkipProbeAssetCheck",
              type: "多选 ABI + 3 × MSBuild Boolean",
              defaultVal: "arm64-v8a（含 ICE+Opus 时强制校验）",
              options: [
                { value: "arm64-v8a", label: "真机 ARM64 架构（默认，含 libopus/libjuice/msquic）", isDefault: true },
                { value: "x86_64", label: "模拟器 x86_64 架构" }
              ],
              scope: "Android 构建与原生编译",
              storage: "MSBuild 属性 / 构建脚本参数",
              file: "src/RelaxDesk.Android/RelaxDesk.Android.csproj:2-55; scripts/build-android-quic.sh",
              desc: "控制 Android 原生 QUIC/ICE/Opus 动态库（16 KB 页对齐）与 APK 打包检查。"
            }
          ]
        }
      ]
    }
  ]
};
