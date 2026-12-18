# RelaxPack 验证记录

审查基线为 2026-12-02 的 main，完整 SHA 为 95217af236394b99aaac9ac7f449b8b38498ce62。GitHub API、本地 HEAD 和本地 origin/main 跟踪引用一致。RelaxDesk 的打包配置与验收脚本放在本目录。工具源码位于 [RelaxPack 仓库](https://github.com/nanaminato/RelaxPack)，CI 使用本目录 `SOURCE-REVISION.txt` 固定的提交。

## Inno Setup 基线

分支已同步远端 main 的 `1bd8ae57b2e22a2b34355526e142360ff2d146c2`。上游角色包默认纳入 libjuice 1.7.6，并记录原生 DLL 哈希及许可。标准安装包和 Inno 对照继续接收同一构建产物。Inno 的虚拟麦克风驱动机器安装路径及编译计时仍可用。常规角色不包含驱动。RelaxPack 对照构建器会拒绝含虚拟麦克风驱动的角色包，这一可选发布形态继续使用 Inno，尚未纳入 RelaxPack 迁移验收。

| 项目 | 当前 main 行为 |
| --- | --- |
| 构建 | package-roles.ps1 从干净提交发布两个独立角色，附原生模块、FFmpeg 和 SHA-256 清单。默认应用需要 .NET 11 Desktop Runtime，自包含发布可选，Host 的服务及输入辅助进程自包含。package-exe-installers.ps1 只接受同提交且哈希验证通过的角色包，并核对 Inno Setup 7.1.1 的 Authenticode 签名和发布者。 |
| 文件和目录 | 每用户安装，默认位于 LocalAppData/Programs/RelaxDesk/<Role>。自定义目录必须在本地，安装树拒绝链接和 Junction。使用带内容标识的版本子目录和哈希收据。 |
| 升级/卸载 | 校验旧收据，拒绝覆盖外部文件和外部快捷方式，查询目标应用进程，安装后核验新版本、更新登记并清理旧版本。卸载按收据清理，程序目录外的用户数据保留。 |
| 注册表和快捷方式 | 每角色 HKCU 登记，开始菜单快捷方式与可选桌面快捷方式，Viewer 的 HKCU App Paths 提供 rdesk。检查外部 rdesk 注册冲突。Inno Setup 提供已安装应用和卸载入口。 |
| 权限、服务和启动行为 | PrivilegesRequired=lowest。普通安装流程没有防火墙或 SCM 操作。Host 的独立服务维护入口负责提权。交互安装支持可选启动，静默安装跳过。 |
| CI 和发布 | session-admission-preview.yml 在指定 release 分支验证 Inno 编译器和两个角色安装器，执行用户级生命周期测试，跳过机器服务预览，然后校验哈希并发布特定预览版。此变更没有切换发布链路。 |

## 常规安装包构建

按[标准安装包构建说明](../../docs/guides/EXE-INSTALLERS.md#从源码构建标准-relaxpack-安装包)检出工具，再从 RelaxDesk 根目录运行。常规打包入口使用 RelaxPack，生成两个 Setup.exe、`SHA256SUMS.txt` 和 `candidates.json`。标准出包 CI 使用同一入口，校验两种部署模式的安装包并上传产物。Inno 对照 CI 继续生成迁移套件和测试报告。

```powershell
./scripts/package-roles.ps1 -OutputDirectory build/release-roles
./scripts/package-installers.ps1 -RoleDirectory build/release-roles -OutputDirectory build/release-installers -RelaxPackSourceDirectory build/RelaxPack
```

签名时传入 `-SignTool` 和 `-CertificateThumbprint`，需要时间戳时再传入 `-TimestampUrl`。输出清单记录签名完成后的文件哈希。重打历史角色 ZIP 时，可用 `-SourceRevision` 指定载荷清单中的完整提交 SHA。

独立出包工作流首次运行从 `69ac281` 生成两个部署模式的四个 Setup.exe。下载后核对清单哈希，并在 Windows Home x64 的两个临时标准账户中分别验收两种模式。四个包均通过首次静默安装、程序版本检查、两个快捷方式、已安装应用登记、缓存卸载器卸载及外部数据保留检查。两个 Viewer 包还通过 `rdesk.exe` 的 Windows Shell 启动检查。账户及配置文件已清理。[独立出包产物](https://github.com/nanaminato/RelaxDesk/actions/runs/47322901794#artifacts)

需要回退或打包包含虚拟麦克风驱动的角色时，提供已验证的 Inno Setup 7.1.1 编译器目录，使用另一个输出目录。历史预览版工作流仍保留原有发布规则。

```powershell
./scripts/package-installers.ps1 -RoleDirectory build/release-roles -OutputDirectory build/inno-installers -UseInno -CompilerDirectory C:/Tools/Inno-7.1.1
```

## 本地实验结果

Windows x64 build 26300，.NET SDK 11.0.100。由当前 Viewer 工程发布目录生成未签名的框架依赖候选包，并使用已有原生 DLL。静默安装及卸载成功，安装后的原生 DLL SHA-256 匹配输入。候选源采用直接 dotnet publish，体积和行为不代表含 FFmpeg、收据及角色发布元数据的正式安装包。

- 输入文件合计 3,166,957 B，候选 Setup.exe 为 5,152,998 B。
- SHA-256 为 B152D1BAF49E40DDBDB47E314C1E160E3BE61A621895C7AFA274AE285033F381。
- 本次打包 141.8 ms，静默安装 357.4 ms，静默卸载 48.1 ms，均包含进程启动。
- x64 Native AOT 引擎为 3,823,104 B，压缩自包含单文件原型为 40,493,912 B。各运行九次 --version，墙钟中位数分别为 14.9 ms 和 71.2 ms。这只是同机启动冒烟测量。用同一 Viewer 载荷进入确认提示、等待用户输入时，单次采样的工作集分别为 12,947,456 B 和 76,939,264 B。此采样不代表安装过程中峰值或冷启动表现。

在复制出的独立目录验证了 Release 构建、AOT 发布、普通目录打包、静默安装/升级/修复/卸载、锁定文件、受损安装包、降级拦截和模拟重命名中断。另验证了普通框架依赖 .NET 控制台与 WPF 示例的安装、进程冒烟和卸载。沙箱内构建 WPF 时通过 MSBuild 属性 TargetPlatformDisplayName=Windows 避开受限的注册表查询。通过桌面窗口检查了 Studio 启动、产品表单和原始 JSON 页。Studio 导入、保存和一键构建仍需完整交互验收。App Paths、服务、UAC 和 Windows Home 矩阵未验证。

## 尚未达成发布门槛

启用显式迁移断言后，Windows 托管 CI 的框架依赖和自包含报告均记录 `viewer_preferences_migration=VERIFIED`，每种模式通过 69 项检查。两份报告均来自实际 Inno 安装、应用启动和切换后的哈希核对。[迁移验收报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47005084500)

在专用 Windows Home 测试账号中，用同一组角色 ZIP 构建 Inno 和 RelaxPack 产物，再从仓库根目录运行以下命令。测试用虚构连接历史触发 Viewer 导入，核对切换前后的偏好与设备库哈希。遇到既有安装、快捷方式、运行别名或 Viewer 夹具文件时，脚本会在安装前停止。测试会留下供核对的 Viewer 数据。

```powershell
./scripts/test-exe-installers.ps1 -InstallerDirectory build/comparison-inno -OutputDirectory build/home-inno-migration -RunUserIntegration -SkipMachineServicePreview -RelaxPackCandidates build/comparison-relaxpack -VerifyViewerPreferencesMigration
```

也可下载对应模式的 `relaxpack-migration-kit-*`，解压后将 `-InstallerDirectory` 指向其中的 `migration-kit/inno`，将 `-RelaxPackCandidates` 指向 `comparison-relaxpack-migration`。套件的旧版和新版安装器由相同角色 ZIP 构建，RelaxPack Viewer 启用了正式 `rdesk.exe` 别名。[迁移套件](https://github.com/nanaminato/RelaxDesk/actions/runs/47113762182#artifacts)

同一份 CI 产物下载到 Windows Home x64 后，框架依赖版和自包含版分别在新建的标准账户中通过 75 项检查。两轮均验证了 Inno → RelaxPack → Inno、Viewer 偏好和设备库保留、正式别名登记接管与清理，以及 Inno 的 Shell 别名启动。临时账户和配置文件已清理，原账户仍保留两个 Inno 安装登记。本轮为静默迁移验收，跳过了机器级预览和 Windows 设置中的图形卸载。

使用 `56f8a73` 的 CI 迁移套件，在 Windows Home x64 的两个临时标准账户中复测。框架依赖和自包含各通过 82 项检查。两份报告的 `run_alias_lookup` 和 `relaxpack_run_alias_lookup` 均为 `PASS_SHELL_EXECUTE`，确认切换前后的 `rdesk.exe` 均通过 Windows Shell 启动正确的 Viewer 并打开窗口。两份报告也确认偏好保留和 Inno 回退，临时账户和配置文件均已清理。对应托管运行器各通过 81 项检查，使用完整路径验证窗口启动并分别记录 Shell 查找结果。[CI 套件与托管报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47130071325#artifacts)

### 图形安装与完成页验收

使用默认打包入口生成的 `94b1c26` 框架依赖 Viewer 包，在 Windows Home x64 不传语言参数启动预览。语言列表显示四种内置语言，默认选中系统的简体中文。切换到繁体中文后，预览页、桌面捷径组件说明和完成页均使用繁体中文。选取组件后显示 23 个文件和 2 个捷径，关闭预览后目标目录仍不存在。[构建产物](https://github.com/nanaminato/RelaxDesk/actions/runs/47134582765#artifacts)

使用 `56f8a73` 生成的自包含标准 Viewer 安装包，在 Windows Home x64 临时标准账户中完成简体中文图形验收。使用默认目录，显式选择桌面组件，从完成页打开 Viewer，并核对其进程路径及主窗口。关闭测试进程后，从已安装应用登记定位缓存引擎，运行图形卸载，确认卸载完成页及安装目录、两个快捷方式、App Paths 别名和卸载登记均已清理。临时账户和配置文件已移除。安装和卸载使用同一份 CI 产物。[标准安装包](https://github.com/nanaminato/RelaxDesk/actions/runs/47130071325#artifacts)

在 Windows Home x64 上用下载的 `7a69831` 自包含标准 Viewer 安装包完成了简体中文预览。显式选中桌面组件后，摘要显示 430 个文件、2 个快捷方式，并展示完成页的「打开应用」入口。预览以 0 退出，测试目标未创建。此项只覆盖预览。

后续带品牌的标准交付包同样完成两种模式的构建与迁移，各通过 81 项检查。下载的四个安装包均通过预期 SHA-256、内嵌载荷和角色图标核对，Windows Shell 的 32×32 图标与对应源提交的图标逐像素一致。框架依赖 Viewer 的简体中文预览显示角色图标、23 个文件和 2 个快捷方式，退出时未创建目标目录。[标准交付与报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47125943895#artifacts)

角色对照 CI 通过后，以 `relaxpack-role-installers-framework-dependent` 和 `relaxpack-role-installers-self-contained` 上传未签名 Host、Viewer 候选包及校验清单。每个候选包包含完成页启动选项，可用于测试该入口。CI 候选包使用固定的桌面快捷方式，且默认不登记到「已安装的应用」。要同时验收可选桌面组件和应用登记，请使用下述组合候选配置。

已下载首次双模式交付的四个 Setup.exe，并逐一核对实际长度、候选清单与 SHA256SUMS.txt。CLI 验证了嵌入载荷及完成页应用入口。四个下载包均通过 Windows Home 上的首次静默安装、链接与版本核对、静默卸载和外部数据保留检查。[下载 CI 产物](https://github.com/nanaminato/RelaxDesk/actions/runs/47007361520#artifacts)

在非提权的 Windows Home 测试账号中，使用带 `-OfferLaunchAfterInstall -CreateShortcuts -OptionalDesktopShortcut -RegisterInstalledApp` 的候选包。下面的命令从候选清单定位 Viewer 并复核哈希，然后打开实际安装界面。使用本机独立测试目录，并先确认该目录不存在。

```powershell
$candidateRoot = (Resolve-Path build/relaxpack-home-combined-candidates).Path
$viewer = Get-Content (Join-Path $candidateRoot 'candidates.json') -Raw |
    ConvertFrom-Json | Where-Object role -CEQ viewer
$setup = Join-Path $candidateRoot $viewer.setup
if ((Get-FileHash -LiteralPath $setup).Hash -cne $viewer.sha256) { throw 'Viewer candidate checksum mismatch' }
$target = Join-Path $PWD 'build/home-viewer-graphical-install'
if (Test-Path -LiteralPath $target) { throw 'Choose an unused install directory' }
& $setup --gui --directory $target --language zh-CN --log "$target.log"
```

选中桌面组件并完成安装。单击「打开应用」，确认出现 Viewer 窗口，并在任务管理器中核对进程映像来自测试目录。退出 Viewer 后，从 Windows「已安装的应用」启动卸载，检查已安装应用登记、开始菜单链接、桌面链接和测试安装目录均已清理。保留安装日志、安装器 SHA-256 和 Windows 版本，记录完成页、应用启动及卸载结果。

已完成同载荷的单次构建比较。发布前仍需在 Windows 10/11 Home 专用账号上比较启动与安装时的内存，以及首次安装、升级、静默卸载、快捷方式、rdesk、应用运行、已安装应用登记和与既有 Inno 版本的迁移。当前候选使用隔离目录。

迁移验收前从目标 Windows 账户运行 `./packaging/relaxpack/Get-RoleMigrationState.ps1`。输出 JSON 按角色列出当前用户的安装登记和 Inno 收据根路径。Viewer 的 `viewerRunAliases` 列出当前用户和系统范围的 `rdesk.exe` 与 `relaxpack-rdesk.exe` 登记。空数组表示未找到别名键，`target: null` 表示键存在但没有默认目标值，仍需在验收前核对。静默候选包可能未启用已安装应用登记，因此 `NO_REGISTRATION` 仍须结合目标目录和收据判断。脚本执行只读查询。

在 Windows 2025 托管验收中，框架依赖和自包含两种模式各验证了 Host 与 Viewer 的 Inno 目录保护。针对真实 Inno 安装目录运行同载荷 RelaxPack 包时，四次尝试均因缺少 RelaxPack 收据返回退出码 `4`。测试核对 Inno 收据登记、载荷和快捷方式，随后完成正常卸载。此结果覆盖拒绝覆盖这一迁移保护；用户数据迁移和发布切换仍待验证。[双模式验收](https://github.com/nanaminato/RelaxDesk/actions/runs/46999307450)

后续切换演练的两种模式均通过 66 项检查。Host 和 Viewer 从 Inno 正常卸载后，RelaxPack 成功复用原测试路径，写入自身收据并在卸载时清理目录。测试把 Inno 保留的 Host 文件移到安装目录外，再核对切换前后的 SHA-256。此结果覆盖测试夹具中的文件保留。实际应用数据的读取和 Windows Home 上的切换仍待验收。[切换报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47000353993)

新增 Viewer 配置夹具后，框架依赖和自包含模式各通过 69 项检查。Inno 安装的 Viewer 将虚构的旧版连接历史导入设备库，导入项保留了非默认的全屏和帧率偏好。换用 RelaxPack 后，Viewer 正常打开并退出，卸载后偏好文件与设备库的 SHA-256 均保持一致。本次未验证凭据、远端连接或 Windows Home 环境。[Viewer 配置切换报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47001581784)

## 同载荷实测

在 Windows 11 Home x64 上，提交 `91a1f65` 的框架依赖候选包通过 Host 和 Viewer 的首次静默安装及卸载。两套安装均核对了已安装 `juice.dll` 的 SHA-256，并从安装目录运行实际应用的 `--ice-runtime-check`，成功收集 libjuice 回环候选。该检查已加入候选包生命周期脚本，结果记录在 `iceRuntimeVerified`。本轮覆盖回环运行时冒烟测试。[对应候选包及迁移报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47341902296#artifacts)

引擎 0.1.1 所在的提交 `ab83a51` 重新完成了框架依赖和自包含两种模式的托管对照。两种模式均通过 RelaxPack 首次安装和卸载、Inno 用户级生命周期、Viewer 偏好迁移及 Inno 回退。Windows 托管环境的 Shell 未能按名称解析 `rdesk.exe`，报告单独记录了该项。四组同载荷产物中，RelaxPack 编译耗时为 2.03–10.55 秒，Inno 7.1.1 为 14.33–52.52 秒。RelaxPack 的安装包更大。各角色的具体体积、构建耗时及载荷哈希记录在 `comparison.json`。[0.1.1 对照报告和实际安装包](https://github.com/nanaminato/RelaxDesk/actions/runs/47333941289#artifacts)

在 Windows 11 Home x64 build 26300 上，两套框架依赖 Viewer 迁移安装器各交替启动 5 次。由 `Start-Process` 前开始计时，每轮轮询安装器进程及其子进程的 Viewer 主窗口，检测到窗口后关闭，未开始安装。RelaxPack 的首窗口耗时中位数为 312.54 ms（309.38–370.17 ms），Inno 为 839.69 ms（825.05–885.62 ms）。两套安装器均以英文运行。这组数据反映本机从进程启动到检测到窗口的时间，包含 Windows 调度和轮询延迟。[同载荷迁移套件](https://github.com/nanaminato/RelaxDesk/actions/runs/47130071325#artifacts)

提交 `69ac281` 的 Windows 托管对照按部署模式从同一份角色 ZIP 构建 RelaxPack 候选包和 Inno 7.1.1 安装包。每种模式通过 81 项生命周期和迁移检查，确认 Viewer 偏好及设备库保留，并能回退到 Inno。下表为单次测量，编译耗时包含打包进程启动。[验收报告及候选包](https://github.com/nanaminato/RelaxDesk/actions/runs/47322901795#artifacts)

| 部署模式 | 角色 | RelaxPack EXE | Inno EXE | RelaxPack 编译 | Inno 编译 |
| --- | --- | ---: | ---: | ---: | ---: |
| 框架依赖 | Host | 131,060,576 B | 92,525,385 B | 7.846 s | 35.546 s |
| 框架依赖 | Viewer | 48,346,448 B | 34,107,768 B | 2.432 s | 12.794 s |
| 自包含 | Host | 238,632,216 B | 167,757,141 B | 12.272 s | 58.092 s |
| 自包含 | Viewer | 116,143,352 B | 81,429,583 B | 5.966 s | 29.244 s |

实际下载的四个标准候选包也在 Windows Home 上完成了从 `7e8acd4` 到 `7754e5b` 的同部署模式升级。框架依赖 Host／Viewer 单次升级用时 2.609／1.066 s，自包含用时 4.022／2.004 s。四条路径均通过文件占用与降级拦截、修复、两类快捷方式、程序版本、静默卸载和外部数据保留检查。

在 Windows Home 上，用下载的 `7e8acd4` 候选包验证了两个角色的跨部署模式升级。框架依赖版 `91cd625` 升至自包含版时，Host 和 Viewer 单次升级分别用时 4.034 s 和 1.554 s。自包含版 `427d782` 升至框架依赖版时，分别用时 2.879 s 和 1.461 s。四条升级路径均通过文件占用与降级拦截、修复、程序版本、双快捷方式、卸载及外部数据保留检查。两组源版本不同，计时只代表各自单次运行。

使用 `33f4598` 框架依赖角色载荷和含完成页可选启动功能的引擎，在 Windows Home 上重新构建组合候选。首次静默安装显式选中桌面组件。Host 和 Viewer 均通过双快捷方式、已安装应用登记及图标、版本和缓存卸载验收。Viewer 通过 Windows Shell 按 `relaxpack-rdesk.exe` 名称执行版本检查，卸载清理了候选 App Paths 登记，原有 `rdesk.exe` 登记保持不变。候选包和报告位于本机 `build/relaxpack-home-combined-candidates` 和 `build/relaxpack-home-combined-validation`。本轮只执行静默路径。

在本机 Windows Home x64 build 26300 上，框架依赖的 Host 和 Viewer 候选包从 `91cd625` 升级到 `33f4598`。两个角色通过独立的首次静默安装验收和静默升级验收。核对了程序版本、每个角色的两个快捷方式、已安装应用登记及缓存卸载器、卸载清理和安装目录外数据保留。升级验收额外核对文件占用拦截、降级拦截和修复。Host 和 Viewer 单次升级分别用时 2.330 s 和 1.385 s，采样工作集峰值分别为 33,599,488 B 和 23,097,344 B。本轮候选包未配置 Viewer 运行别名，Inno 迁移与图形安装仍待在 Windows Home 验收。

本机工作区的 `build/relaxpack-framework-comparison-relaxpack` 和 `build/relaxpack-framework-comparison-inno` 分别保留 `33f4598` 同载荷实验的候选包与 Inno 基线包。比较脚本会独立核对两个目录的 EXE 长度和 SHA-256。较新的 `build/relaxpack-role-report-contract` 保留 `91cd625` 载荷的两份未签名候选包及 `candidates.json`，对应的静默验收报告位于 `build/relaxpack-role-report-validation/fresh-results.json`。这些路径是本机生成目录。

Windows 2025 托管对照从提交 `13964a8` 分别重建了框架依赖和自包含载荷。两种模式的 RelaxPack 均通过 Host 与 Viewer 的首次静默安装、程序版本检查、开始菜单及桌面快捷方式检查和静默卸载。两种模式的 Inno 均通过 52 项用户级断言。当前用户的 RelaxPack 应用登记需要标准用户令牌，因此沿用本机单独验收。托管 Shell 无法按名称定位 Inno 的 `rdesk.exe`，该项通过登记的绝对路径验证程序启动。[双模式报告](https://github.com/nanaminato/RelaxDesk/actions/runs/46920428853)

框架依赖模式下，Host 的首次静默安装单次用时为 RelaxPack 1.81 秒和 Inno 11.17 秒。Viewer 分别为 0.69 秒和 4.05 秒。安装程序的直接启动进程工作集峰值样本分别为 Host 22.16 MB 和 18.36 MB、Viewer 18.34 MB 和 18.36 MB。样本仅覆盖直接启动的进程，两个安装器启用的登记功能有差异。

框架依赖构建使用源提交 `33f4598f4e191308737fbf7e06a4fc8563cf62d2`。两套未签名安装器使用同一份角色 ZIP，比较脚本核对了输入和输出哈希。以下为本机单次编译计时。

| 角色 | RelaxPack EXE | Inno 7.1.1 EXE | RelaxPack 编译 | Inno 编译 |
| --- | ---: | ---: | ---: | ---: |
| Host | 130,686,352 B | 92,364,329 B | 3.63 s | 19.51 s |
| Viewer | 48,130,784 B | 34,060,925 B | 1.29 s | 7.72 s |

本次 RelaxPack 两个角色均通过本机静默安装和卸载。Host 和 Viewer 首次安装分别用时 2.95 秒和 1.70 秒。当前账号已有 `rdesk.exe` 登记，Inno 用户级验收需要干净账号，本次只对照 Inno 的构建结果。

在干净的 GitHub Windows runner 上，提交 `ad440e3` 从同一对角色 ZIP 重建了两套安装包。Inno 用户级生命周期验收通过 52 项断言。托管环境中，原名 `rdesk.exe` 的 Shell 查找报告找不到文件，脚本按现有托管验收规则改用已登记的绝对路径验证应用启动。该结果保留在 [运行产物](https://github.com/nanaminato/RelaxDesk/actions/runs/46906788131) 中。

| 角色 | RelaxPack EXE | Inno EXE | RelaxPack 编译 | Inno 编译 | Inno 静默安装 | Inno 启动进程采样峰值 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Host | 238,194,656 B | 167,597,561 B | 12.322 s | 66.518 s | 20.393 s | 18,350,080 B |
| Viewer | 115,862,712 B | 81,392,001 B | 6.022 s | 31.383 s | 9.987 s | 18,374,656 B |

Inno 工作集只采样由测试脚本直接启动的进程，未统计其子进程。本次 runner 仅采集了 Inno 安装运行数据，不能和其他机器上的 RelaxPack 内存数据直接比较。

新版对照工作流也从同一 runner 运行 RelaxPack 首次安装和卸载，保存 `fresh-results.json`。本地可用 `Test-RoleUpgrade.ps1 -FreshOnly -VerifyRoleIsolation -NextCandidates <候选输出目录> -OutputDirectory <新的测试目录>` 复测。脚本核对已安装应用版本和目录外数据，并在两个角色共存时分别验证卸载一个角色后另一个角色仍可运行。两套报告的内存均仅覆盖直接启动的进程。

以下为本地 x64 实装记录。文件数和大小包含安装回执，分配大小为安装目录内普通文件的 Windows `FILE_STANDARD_INFO.AllocationSize` 之和，目录元数据和共享驱动存储不计入。两种发布方式来自不同提交，表中的差值包含载荷版本差异。

| 角色 | 发布方式 | 载荷提交 | Setup 字节 | 实装文件数 | 实装逻辑字节 | 实装分配字节 |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| Host | Mixed | `33f4598` | 131,445,008 | 463 | 295,340,609 | 296,195,952 |
| Viewer | Framework-dependent | `33f4598` | 48,889,472 | 24 | 114,173,308 | 114,221,632 |
| Host | Self-contained | `f934495` | 239,005,480 | 1,065 | 536,204,898 | 538,204,152 |
| Viewer | Self-contained | `f934495` | 116,344,688 | 434 | 267,223,236 | 268,047,016 |

`Build-RoleCandidates.ps1` 会逐个检查角色入口的发布方式和架构，并在 `candidates.json` 中记录各应用及其运行时要求。Host Service 和 ElevatedInput 必须是 x64 自包含发布。非单文件的自包含应用还要包含 x64 的本地 hostfxr、hostpolicy、CoreCLR 和托管核心库。生成的安装先决条件取自实际 Framework-dependent 载荷。所有 win-x64 角色候选包都使用 x64 Bootstrapper，包括从工具目录自动发现引擎的构建。

使用 Bootstrapper 0.1.9 或更新版本时，可加 `-Compression solidBrotli` 生成发行压缩候选包。默认仍为 `optimal`，所选档位会写入 `candidates.json`。[同源压缩对照](COMPRESSION-BENCHMARK.md)记录了实际 Setup 的体积和安装开销。

使用 Bootstrapper 0.1.10 或更新版本时，可选 `-Compression solidBrotliDedup`，对同一固实组内完全相同的文件去重。基础组和每个组件独立去重，保留原有的组件选择行为和所有安装路径。

使用 `f934495` 自包含候选 Setup 中经哈希核对的原始载荷重新组装输入 ZIP 后，Host 的 .NET Runtime Pack 为 404,070,408 字节，其他原生 PE 为 112,540,672 字节。Viewer 分别为 143,484,024 和 111,435,264 字节。重新生成的两份 Setup 均通过安装、程序启动、卸载和角色隔离测试。

两套报告现同时记录每个操作的采样峰值工作集与采样峰值私有字节。私有字节包含进程独占的已提交虚拟内存，工作集反映采样时驻留物理内存的页面。Windows Home 上一次 `7754e5b` 框架依赖候选首次静默安装的 Host 工作集／私有字节峰值为 22,118,400／9,236,480 B，Viewer 为 18,255,872／5,337,088 B。此次采样仅运行了 RelaxPack 候选，同机 Inno 私有字节数据仍待对照工作流输出。

同一台 Windows Home 机器上，`7754e5b` 自包含 Host 和 Viewer 分别用时 2,748.0 ms 和 1,581.6 ms 完成首次静默安装，工作集／私有字节采样峰值分别为 27,684,864／14,811,136 B 和 21,757,952／8,859,648 B。两份包均通过版本检查、静默卸载和安装目录外数据保留检查。每个角色与部署模式均为单次测量。

Windows hosted 对照按部署模式在同一 runner 上用相同角色 ZIP 构建两种安装包。下表为首次静默安装的单次测量，每格依次为耗时（ms）、工作集采样峰值（B）和私有字节采样峰值（B）。两种安装均创建桌面及开始菜单快捷方式。Inno 同时进行了正式安装登记，RelaxPack 候选在 hosted runner 未启用已安装应用登记或 Viewer 运行别名。采样范围为直接启动的进程。[原始报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47099756556#artifacts)

| 部署模式 | 角色 | Inno | RelaxPack |
| --- | --- | ---: | ---: |
| 框架依赖 | Host | 11,961.6 / 18,354,176 / 13,205,504 | 1,888.0 / 22,347,776 / 9,228,288 |
| 框架依赖 | Viewer | 4,431.9 / 18,350,080 / 13,197,312 | 796.4 / 15,179,776 / 4,530,176 |
| 自包含 | Host | 21,892.3 / 18,358,272 / 13,185,024 | 3,916.7 / 27,529,216 / 14,512,128 |
| 自包含 | Viewer | 9,978.6 / 18,386,944 / 13,217,792 | 2,063.6 / 22,147,072 / 8,855,552 |

同一轮的构建报告记录了 `c220c42` 角色的输出体积（B）和安装包编译耗时（ms）。Inno 编译器为 7.1.1。

| 部署模式 | 角色 | Inno 体积 / 编译耗时 | RelaxPack 体积 / 编译耗时 |
| --- | --- | ---: | ---: |
| 框架依赖 | Host | 92,530,239 / 37,819.9 | 131,040,040 / 7,265.8 |
| 框架依赖 | Viewer | 34,102,563 / 15,009.2 | 48,325,960 / 2,577.8 |
| 自包含 | Host | 167,764,404 / 62,370.2 | 238,611,704 / 12,331.4 |
| 自包含 | Viewer | 81,441,620 / 29,128.5 | 116,122,864 / 6,130.7 |

两种部署模式均通过 RelaxPack 首次安装及卸载，以及 69 项 Inno 生命周期和切换断言。两个报告均确认了 Viewer 偏好迁移。此工作流使用 Windows 2025 runner，Windows Home 干净账户的迁移和图形安装仍待验收。

下载的四个 `c220c42` RelaxPack 候选均通过安装包清单的字节数和 SHA-256 核对，并在 Windows Home 上从 `7754e5b` 完成同部署模式升级。四条路径均通过文件占用与降级拦截、修复、程序版本、双快捷方式、静默卸载及安装目录外数据保留检查。框架依赖 Host／Viewer 的单次升级分别耗时 2.296／1.183 s，自包含分别为 4.660／2.031 s。

提交 `c759607` 的[同机实测](https://github.com/nanaminato/RelaxDesk/actions/runs/46908597861)同时通过了 RelaxPack 首次安装及卸载和 Inno 的 52 项用户级断言。下表为首次静默安装的单次墙钟耗时及启动进程工作集采样。Inno 测试启用了桌面快捷方式与其正式登记逻辑，RelaxPack 用基础候选配置。这是两种实际配置的对照，内存也未包含子进程。

| 角色 | RelaxPack 安装 | Inno 安装 | RelaxPack 工作集峰值样本 | Inno 工作集峰值样本 |
| --- | ---: | ---: | ---: | ---: |
| Host | 3.365 s | 14.641 s | 23,494,656 B | 18,370,560 B |
| Viewer | 1.609 s | 7.040 s | 17,833,984 B | 18,370,560 B |

同步 `main` 的 `c9718b9` 后，在合并提交 `427d7822aab902ac39d19ce467efdeb248f5e9c2` 重新发布自包含角色载荷。应用源码与该 main 提交一致，原生模块源码无差异，因此复用了前一次构建的 x64 DLL。两个打包器使用同一对已校验的角色 ZIP。

| 角色 | RelaxPack EXE | Inno EXE | RelaxPack 编译 | Inno 编译 | RelaxPack 静默升级 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Host | 238,180,048 B | 167,604,351 B | 6.701 s | 35.751 s | 2.867 s |
| Viewer | 115,849,672 B | 81,392,353 B | 3.275 s | 18.046 s | 2.374 s |

两份 RelaxPack 安装包通过从 `edbe8d5` 版本升级、占用拦截、降级拦截、修复、卸载及数据保留验收。另在新安装目录中实际运行了 Host 和 Viewer 的 `--version`，两者均返回本次发布版本，随后完成卸载。Inno 仅完成构建对照，应用生命周期和内存对照仍待在干净账号上运行。

### 首轮比较

在 Windows x64 build 26300 上，使用分支提交 `edbe8d5381cc9c0bfb36d3f5a4d41e4e41edf0c8`，重新编译原生 DLL 并发布完整的自包含 Host 和 Viewer 角色。两个编译器使用同一对经 SHA-256 校验的角色 ZIP。Inno Setup 7.1.1 按 CI 固定哈希和 Authenticode 验签步骤获取，最终四个安装包均未签名。下表是同一台机器上的单次测量。

| 角色 | RelaxPack EXE | Inno EXE | RelaxPack 编译 | Inno 编译 | RelaxPack 静默升级 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Host | 238,142,296 B | 167,587,717 B | 7.318 s | 35.898 s | 2.863 s |
| Viewer | 115,835,632 B | 81,375,639 B | 3.532 s | 18.133 s | 2.687 s |

用相同 Viewer 载荷和同一个引擎复测 Deflate 级别。默认 `optimal` 生成 115,835,632 B，用时 3.616 s。`smallestSize` 生成 112,085,080 B，用时 7.497 s。两份产物均通过静默安装、版本核对和静默卸载。该设置在本次单次测量中减少约 3.2% 体积，编译耗时约翻倍。

RelaxPack 两个角色均通过了从历史提交 `761cfe2` 构建的安装包升级到上述版本的验收，包括锁定时拒绝升级、阻止降级、修复、静默卸载和保护安装目录外的数据。Inno 用户级验收检测到当前账号已有 rdesk 别名，预检停止，未运行其安装生命周期。测量期间 main 已更新至 `c9718b9`，上述结果对应经验证的分支提交。

复跑同一升级验收时，每隔约 25 ms 读取一次安装器进程的工作集。Host 和 Viewer 升级期间的采样峰值分别为 31,182,848 B 和 23,855,104 B，共采集 163 和 62 个有效样本。报告按操作记录样本数和采样峰值，未取得有效样本时峰值为 null。采样可能漏过短时峰值，且只统计安装器进程。本次没有取得 Inno 内存数据。

两套安装器出包后，用下面的命令生成逐角色的体积和编译耗时对照 JSON。脚本会核对源提交、角色 ZIP 的 SHA-256、版本、签名策略和实际 EXE 的哈希与字节数。两项计时均包含进程启动，排除角色 ZIP 验证、解压和外部产物核验。Inno 计时覆盖 ISCC 调用。RelaxPack 计时覆盖完整 CLI 调用，包含写出内置校验和清单。旧版 Inno 清单没有计时字段，报告中的 Inno 耗时会是 null。

```powershell
.\packaging\relaxpack\Compare-RoleInstallers.ps1 -RelaxPackManifest build/relaxpack-role-candidates/candidates.json -InnoManifest build/inno-installers/installers.json
```



## 复现 Viewer 实验

按常规安装包构建步骤检出并构建 RelaxPack。如果已有同一提交的 Host 和 Viewer 角色 ZIP 及其 `.sha256` 文件，可从同一载荷直接构建两个 RelaxPack 候选包。

```powershell
.\packaging\relaxpack\Build-RoleCandidates.ps1 -RoleDirectory build/roles-current -OutputDirectory build/relaxpack-role-candidates -Cli build/RelaxPack/src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll -Engine build/RelaxPack/out/engine/RelaxPack.Bootstrapper.exe
```

脚本默认要求角色包源提交匹配当前 HEAD。复测历史发布时可用 `-SourceRevision` 指定完整 SHA。脚本检查 ZIP 校验和、内部文件收据、角色与版本一致性，并生成 `candidates.json`，其中记录源 ZIP 哈希、源码提交、编译耗时、生成的 EXE 大小和哈希。原始发布版本保留在清单与角色载荷中。安装引擎使用角色包的数值文件版本判断升级顺序。候选包用于隔离目录测试，内容包含角色文件，但尚未部署快捷方式、运行别名和 SCM 变更。

已用历史源提交 `fc7a9bf5660148d068ab629efc449a9775e88b36` 的两份自包含角色 ZIP 在本机实测。两个包均通过静默安装、安装后收据比对和静默卸载。下表为单次测量。构建时间从启动 RelaxPack CLI 开始，已经完成源 ZIP 校验和解压。没有使用同载荷运行 Inno Setup。

| 角色 | EXE 字节 | 编译 | 静默安装 | 静默卸载 |
| --- | ---: | ---: | ---: | ---: |
| Host | 195,489,560 | 6,254.5 ms | 3,381.6 ms | 2,002.6 ms |
| Viewer | 73,170,712 | 2,411.0 ms | 3,957.1 ms | 944.5 ms |

用两个版本的候选输出执行完整的角色升级验收。测试只使用新建的隔离目录，结果保存到 `upgrade-results.json`。

```powershell
.\packaging\relaxpack\Test-RoleUpgrade.ps1 -PreviousCandidates build/relaxpack-old -NextCandidates build/relaxpack-new -OutputDirectory build/relaxpack-upgrade-check
```

每个角色依次验证静默安装、锁定文件时拒绝升级、成功升级、阻止降级、修复缺少的角色元数据、静默卸载及安装目录外的测试数据保留。修复后，脚本还会从安装目录运行 Host、HostShell 和 Viewer 的 `--version`，并把实际输出写入报告。这项检查覆盖程序启动和版本匹配。

对候选包启用 Windows「已安装的应用」登记时，向 `Build-RoleCandidates.ps1` 传入 `-RegisterInstalledApp`。用普通 Windows 账户运行升级验收，旧版使用未启用登记的包，新版使用启用了登记的包，并向 `Test-RoleUpgrade.ps1` 传入 `-VerifyInstalledApps`。脚本检查现有登记冲突、已安装版本、卸载命令和缓存引擎哈希，再用缓存引擎静默卸载并检查登记值删除。

向构建脚本传入 `-CreateShortcuts` 可为每个角色创建开始菜单和桌面快捷方式。开始菜单链接进入与 Inno 相同的 `RelaxDesk` 文件夹。候选链接名带有 `(RelaxPack candidate)`，分别指向 HostShell 和 Viewer。验收脚本的 `-VerifyShortcuts` 会核对实际 Windows 链接目标及卸载清理，可与 `-VerifyInstalledApps` 同时使用。

`-OfferLaunchAfterInstall` 为两个角色配置安装完成页的可选启动入口，使用各自的 HostShell 或 Viewer。该入口仅在非提权的图形安装成功后显示。静默部署跳过此步骤。

同时传入 `-OptionalDesktopShortcut` 会把桌面链接设为默认不选中的安装组件。使用源提交 `91cd625` 的实际 Host 和 Viewer 载荷，已验证默认静默安装仅创建开始菜单链接，`Test-RoleUpgrade.ps1 -FreshOnly -SelectDesktopShortcut` 会显式选择组件并核对两个链接及卸载清理。独立安装引擎测试还覆盖升级保留组件和修复补建链接。两个候选 EXE 的内嵌清单均包含 `en-US`、`zh-CN`、`zh-TW` 和 `ja-JP` 的组件名称与说明。Viewer 日语图形预览显示了日语名称及说明，选中桌面组件后摘要显示两个快捷方式，未创建安装目录。此版本的组件和完成对话框使用系统语言的按钮，图形安装的组件写入路径仍待验收。

用源提交 `427d7822aab902ac39d19ce467efdeb248f5e9c2` 的自包含角色 ZIP 重新出包后，两个角色均通过本机首次静默安装和从已安装应用登记的缓存卸载器执行静默卸载。验收核对了分组开始菜单链接、桌面链接、程序 `--version` 输出和外部用户数据保留。Host 和 Viewer 的单次首次安装分别用时 4.15 秒和 3.52 秒。

升级测试使用 `d37e737` 的候选构建脚本和 `edbe8d5` 的角色 ZIP 生成旧版未分组安装包。运行 `Test-RoleUpgrade.ps1` 时传入 `-VerifyPreviousFlatShortcuts -VerifyInstalledApps`，两个角色均通过未分组链接迁移、文件占用和降级拦截、修复、静默卸载及用户数据保留。Host 和 Viewer 的单次静默升级分别用时 3.56 秒和 3.02 秒。

启用 `-RegisterInstalledApp` 后，候选包将各角色入口程序登记为已安装应用图标。本机静默安装和卸载验证了两个角色的 `DisplayIcon` 值、目标文件和登记清理。Windows 设置中的图标视觉显示未手动核验。

升级验收可使用 `-VerifyInstalledSize`，同时核对 Windows 登记和缓存卸载。Windows Home 上从无体积登记的 `91cd625` 候选升级到用新引擎打包的 `33f4598` 载荷后，Host 和 Viewer 分别写入 288,337 KiB 和 111,494 KiB，均与安装收据的载荷大小匹配。缓存卸载后两条体积登记均已清除。

托管 Windows 的 SCM 验收也通过了机器级 `EstimatedSize` 的类型、预期大小和缓存卸载清理检查。Windows 设置中的体积显示仍待视觉验收。[机器级验收](https://github.com/nanaminato/RelaxDesk/actions/runs/47012454752)

框架依赖候选包从 Host、HostShell 和 Viewer 的发布产物读取运行时要求。源提交 `91cd625` 的实包均检测到 x64 的 `Microsoft.NETCore.App` 和 `Microsoft.WindowsDesktop.App`，最低版本为 `11.0.0`。本机已安装所需运行时，两个角色均通过静默安装、程序版本检查、快捷方式和已安装应用登记检查及静默卸载。本次未在缺少运行时的 Windows Home 环境运行这两个实包。

用 `-RegisterViewerRunAlias` 构建的 Viewer 候选包通过 HKCU App Paths 登记 `relaxpack-rdesk.exe`。用 `-VerifyViewerRunAlias` 验收时，脚本核对别名目标，用 Windows Shell 按名称运行一次 `--version`，并检查卸载清除了候选别名且保留原有 `rdesk.exe` 登记。三项验收已用同一对真实角色候选包同时通过。

验证正式别名时，可另外指定 `-ViewerRunAlias rdesk.exe`。候选清单会在 Viewer 条目中记录选定的别名。应先使用迁移预检确认当前用户和系统范围内的别名状态。本机的冲突测试确认，已有 Inno Viewer 的 HKCU `rdesk.exe` 目标保持不变，候选安装返回退出码 4，指定安装目录未提交。

Windows 2025 托管对照在 Inno 卸载后安装带正式别名的 RelaxPack 候选。框架依赖与自包含各通过 71 项检查，确认 `rdesk.exe` 登记指向新安装目录中的可执行文件、卸载清除目标值，以及 Viewer 偏好和设备库继续保留。[托管迁移报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47102237877#artifacts)

首轮 Windows Home 标准账户复测各通过 75 项断言，当时仅在切换前通过 Windows Shell 解析 Inno 登记的 `rdesk.exe`。上述 82 项复测补齐了切换后的 Shell 启动检查。

`b8336eb` 的后续对照增加了反向回退。两种部署模式各通过 75 项检查。卸载 RelaxPack 后，Inno 在原测试目录重新安装 Viewer，恢复 `rdesk.exe` 登记，再次卸载后清除了别名和已安装应用登记。整轮同时通过 Viewer 偏好迁移检查。[回退报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47103911476#artifacts)

本机使用历史提交 `fc7a9bf` 和 `761cfe2` 的完整角色载荷通过了上述验收。Host 单次升级用时 4,540.7 ms，Viewer 用时 2,882.1 ms。锁定测试使用独占打开的 `package.json`，用户数据测试使用安装目录外的隔离哨兵文件。

从仓库根目录运行。先通过现有 build-native.ps1 生成原生 DLL，或提供已构建的 x64 DLL。使用未占用的输出目录。

```powershell
$native = (Resolve-Path build/native-roles/Release/RelaxDesk.Native.dll).Path
dotnet publish src/RelaxDesk.Viewer -c Release -r win-x64 --no-self-contained "-p:RelaxDeskNativePath=$native" -o build/relaxpack-case/viewer
dotnet build build/RelaxPack/RelaxPack.slnx -c Release
./build/RelaxPack/publish-engine.ps1
$cli = 'build/RelaxPack/src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll'
dotnet $cli compile packaging/relaxpack/viewer-experiment.json build/RelaxPack/out/engine/RelaxPack.Bootstrapper.exe build/relaxpack-viewer-check
$setup = '.\build\relaxpack-viewer-check\RelaxDesk.Viewer-0.4.2-Setup.exe'
& $setup --silent --directory "$PWD/build/relaxpack-viewer-check/install"
& $setup --silent --directory "$PWD/build/relaxpack-viewer-check/install" --uninstall
```

## Driver lifecycle candidate

Inno and RelaxPack share the RelaxDesk release-input verifier. It checks the role receipt, expected INF version, kernel catalog trust, Microsoft hardware driver signing usage, and INF/SYS catalog membership with Windows SDK SignTool on the packaging machine. RelaxPack additionally performs its native x64 package preflight. The produced Setup handles driver verification and deployment through Windows APIs on the destination machine.

The existing RelaxDesk Host maintenance command uses SetupAPI with the RelaxDesk hardware ID, media class, package layout, and a RelaxDesk-specific mutex. It remains the maintenance path for Inno installations. The RelaxPack candidate uses generic SetupAPI operations, an ownership journal and the product's maintenance executable. Use the maintenance path of the installed package throughout install, upgrade and uninstall. Switching installer engines follows the clean uninstall and reinstall procedure below.

The Inno machine Host remains the shipping installer for the virtual microphone. For acceptance in a dedicated **x64 Windows VM**, add `-DriverLifecycleVmCandidate` to `Build-RoleCandidates.ps1` and supply the existing Host ZIP with the distribution driver plus its matched Viewer ZIP. Supply `-Cli` as a tool bundle directory, CLI executable, or CLI DLL. The script verifies both input archives and their file receipts, checks the declared driver hashes and INF version, and calls the RelaxPack catalog and member verifier before compiling the ROOT-device declaration.

The VM Host uses machine scope, the protected default Program Files path, and the candidate identity `RelaxDesk.Host.Machine.Candidate`. The standard SignTool and certificate options can sign the outer Setup. The driver must independently pass catalog and member verification. The Viewer remains a user installation. Per-user shortcut and launch options apply to the Viewer only in this mode. The report includes the payload file count, logical installed payload bytes before installer metadata and filesystem allocation, the compressed Setup size, .NET runtime-pack assets listed by each application dependency receipt, and other native PE files including executable hosts and drivers.

Pass `-RegisterInstalledApp` to exercise the candidate's machine Installed Apps entry and cached uninstaller. The VM harness checks the registered path and digest and uses that uninstaller for the removal phase. The entry remains under the candidate product identity and uses the device and package receipts during removal.

Use a clean VM checkpoint for the first candidate install. For the Inno migration test, record the installed Host version and preserve Host settings, uninstall Inno with its own uninstaller, restart if requested, and check that its virtual microphone instance is gone before installing the candidate. Upgrades and uninstall of the candidate use the same RelaxPack product identity. To return to the Inno path, uninstall the candidate with its own maintenance executable, confirm completion after any requested restart, then install the Inno package. The in-place identity or state handoff between the two installer engines is a separate release gate.

To exercise the actual Host candidate, copy `candidates.json`, `Host-package` and `RelaxDesk-Host-win-x64/VirtualMicrophoneDriver` from each candidate output. Keep their relative paths under one directory per candidate. Run `Test-MachineHostCandidate.ps1 -Phase Inspect -Candidates <candidate-directory> -Cli <cli-exe-or-dll>` to verify the Setup identity and the signed driver proof. Then run `Install`, `Upgrade` and `Uninstall` with `-DedicatedVm -EvidenceDirectory <guest-local-directory>` from an elevated shell. Use the newer candidate directory for both the upgrade and uninstall. The upgrade requires both a newer Host version and a newer driver version. After exit code 3010, reboot and repeat that phase with the same inputs. Run Mixed and Self-contained from separate clean checkpoints and keep their evidence directories. The harness checks the installed Host entry points, the ROOT instance and marker, published INF and version, retirement of the old Store package, and removal of the role and its driver.

### Virtual microphone release readiness

Standard Host and Viewer releases ship without the driver. Keep the microphone protocol and driver lifecycle available for development and dedicated VM testing. Driver lifecycle evidence records `microphoneForwarding: not-tested`; release acceptance also requires an actual Viewer-to-Host microphone stream.

Before enabling forwarding in a release:

1. Verify the wired Host and Service authorization using an already remembered device in machine service mode. The Viewer must prove possession of its device key and start forwarding without a local prompt. Verify that disconnect, lock, and session changes revoke the grant.
2. Verify reader isolation with real Windows accounts on distinct logon sessions. An unauthorized session must be unable to open or read the forwarded audio. Keep `BrokerMicrophoneGrant.ReaderIsolationVerified` disabled until this test passes.
3. Start with a clean Windows snapshot and install the shipped Host candidate and matched Viewer. Use an allowed device to forward a known audio signal and verify that an application on the Host receives it through the installed virtual microphone. Repeat with a denied device, after reconnect, and after a supported driver upgrade. Validate Mixed and Self-contained Host builds, and use a Microsoft-signed driver on default Windows security settings for the final pass.

The release acceptance target is ordinary machine-scope installation followed by microphone forwarding under the saved Host policy. The user should only need the normal installation elevation and to select the virtual microphone in the receiving application if it does not already use that input.
