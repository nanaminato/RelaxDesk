# Windows 安装、升级与卸载

Host 与 Viewer 使用独立的 Windows x64 包：`RelaxDesk-Host-Setup-x64.exe` 和 `RelaxDesk-Viewer-Setup-x64.exe`。未明确要求自包含时，默认构建依赖 .NET 的包，目标机需要安装 .NET 11 Desktop Runtime（x64）。明确要求自包含时，才将 .NET 运行时打入包内。两个包都随附精简版 FFmpeg 共享运行时（`ffmpeg-shared/` 下的 `avcodec-63.dll`、`avutil-61.dll`、`swresample-7.dll`、`swscale-10.dll`），供 4:4:4 模式进程内直调，无需捆绑独立 `ffmpeg.exe`（如需回退到外部 `ffmpeg.exe`，可通过环境变量 `RELAXDESK_FFMPEG_444` 指定路径）。源码构建要求见[项目 README](../../README.md)。

RelaxPack 安装向导提供英语、简体中文、繁体中文和日语。桌面与开始菜单快捷方式使用固定名称 `RelaxDesk Host` 和 `RelaxDesk Viewer`。

## 安装

![Windows 安装包选择：被控电脑装 Host，发起连接的电脑装 Viewer，便携版须完整解压](../images/windows-installation.png)

1. 运行需要的角色安装器，按向导完成安装。默认目录为当前用户的 `%LOCALAPPDATA%\Programs\RelaxDesk\Host` 或 `Viewer`。
2. 从桌面或开始菜单的 `RelaxDesk Host` / `RelaxDesk Viewer` 打开对应应用。支持该功能的 Viewer 安装器还会注册 `rdesk`，可在 Win+R 中输入运行；便携 ZIP 不注册此命令。
3. 设置 Host 登录信息并开始共享，再由 Viewer 连接。首次设备需要 Host 本机批准，受信任设备仍需密码。

两个角色可并存、分别卸载。普通应用安装不自动安装系统服务、开启桌面共享或添加防火墙规则。系统服务由 Host 内的[服务设置](SERVICE-SETUP-UI.md)单独管理。

便携包请完整解压，使用 `Start-RelaxDesk-Host.cmd` 或 `Start-RelaxDesk-Viewer.cmd` 启动，并阅读包内 `README.txt`（英文）或 `README.zh-CN.txt`（中文）；不要只复制 EXE。使用来源可信、版本匹配的两端程序，并检查发布包提供的版本与校验信息。

## 升级与卸载

关闭对应程序后安装新版本或重新安装。文件被占用、被修改或收据不匹配时先检查提示，不要强制覆盖未知文件。配置、设备信任、日志等数据与程序目录分开，卸载应用不意味着清空全部个人数据。

从 Inno 版本切换至 RelaxPack 时，先按角色卸载原安装，再运行新安装包。安装程序复用默认目录。回退时先卸载 RelaxPack，再按角色安装 Inno 版本。两种部署模式已在 Windows Home 的干净标准账户中完成静默切换、Viewer 数据保留和回退验收。[迁移验收](../../packaging/relaxpack/README.md)

从旧的中文快捷方式版本升级时，安装器会在确认旧快捷方式指向本次安装目录后将其移除，避免旧版本文件清理后留下失效入口；不指向本安装目录的快捷方式不会被改动。

在 Windows“应用和功能”中按角色卸载。不再使用系统服务时，先在 Host 中明确卸载服务，再卸载 Host 应用；卸载普通应用不会代替机器级服务维护。

如果旧版缓存卸载器因程序文件缺失而失败，可使用包含缺失文件恢复修复的 RelaxPack 独立引导程序，按现有安装收据清理。请先关闭对应角色，并在安装时使用的 Windows 账户下以普通权限运行。以下命令适用于默认位置的 Host。Viewer 使用产品 ID `RelaxDesk.Viewer` 和对应的安装目录。

```powershell
./RelaxPack.Bootstrapper.exe --gui --uninstall-receipt --product-id RelaxDesk.Host --directory "$env:LOCALAPPDATA/Programs/RelaxDesk/Host"
```

卸载仍要求有效的安装收据，并校验剩余程序文件。安装目录内出现修改过的文件或额外文件时，先按提示检查再重试。

## 从源码构建标准 RelaxPack 安装包

在 Windows x64 上从仓库根目录执行以下命令。先生成两个默认依赖 .NET 的角色 ZIP，再交给独立的 RelaxPack CLI 和安装引擎。明确要求自包含时，在 `package-roles.ps1` 命令加上 `-SelfContained`。

```powershell
git clone https://github.com/nanaminato/RelaxPack.git build/RelaxPack
$relaxPackRevision = (Get-Content packaging/relaxpack/SOURCE-REVISION.txt -Raw).Trim()
git -C build/RelaxPack checkout --detach $relaxPackRevision
$roles = 'build/release-roles'
git clone --depth 1 --branch v1.6.1 https://github.com/xiph/opus.git build/opus/source
./scripts/build-microphone-opus.ps1
./scripts/package-roles.ps1 -OutputDirectory $roles -OpusDirectory build/opus/codec
./scripts/package-installers.ps1 -RoleDirectory $roles -OutputDirectory build/release-installers -RelaxPackSourceDirectory build/RelaxPack
```

### 持久化外部依赖缓存（避免清理 `build/` 后重复下载与编译）

`scripts/package-roles.ps1` 默认从 `build/dependencies/` 读取或下载经过校验的 `ffmpeg-9.1-full_build-shared.zip`（SHA-256 固定校验），并从中仅抽取 `avcodec-63.dll`、`avutil-61.dll`、`swresample-7.dll`、`swscale-10.dll` 与许可证文件。如果你经常清理仓库内的 `build/` 目录，建议将依赖放到仓库外的固定目录（例如 `E:\environments\RelaxDesk\dependencies`）：

- 放入 `ffmpeg-9.1-full_build-shared.zip`
- 将编译好的 Opus 目录放到其中的 `opus-codec\`（含 `opus.dll` 与 `notices\`）

打包时只需设置环境变量 `RELAXDESK_DEPENDENCY_CACHE` 或传入 `-DependencyCacheDirectory`，脚本会自动复用该目录下的 FFmpeg shared 归档与 `opus-codec`（也可继续用 `-FfmpegArchive` 和 `-OpusDirectory` 单独覆盖）：

```powershell
$env:RELAXDESK_DEPENDENCY_CACHE = 'E:\environments\RelaxDesk\dependencies'
pwsh -NoProfile -File ./scripts/package-roles.ps1 -OutputDirectory build/release-roles
pwsh -NoProfile -File ./scripts/package-installers.ps1 -RoleDirectory build/release-roles -OutputDirectory build/release-installers -RelaxPackSourceDirectory build/RelaxPack
```

已有工具包时，可用 `-ToolsDirectory` 指向解压后的 RelaxPack bundle。也可传 `-Cli` 指定 EXE、DLL 或工具目录，按需加 `-Engine` 指向原生 x64 bootstrapper。从源码构建时，使用 `-RelaxPackSourceDirectory` 指向独立仓库的检出目录。CI 按 `packaging/relaxpack/SOURCE-REVISION.txt` 固定的提交构建。角色 ZIP 默认要与当前提交匹配；复用历史产物时，用 `-SourceRevision` 提供 ZIP 元数据记录的完整提交。角色包和安装器的输出都应使用 `build/` 下的新目录。

| 失败阶段 | 优先检查 |
| --- | --- |
| 角色依赖或应用发布 | `scripts/package-roles.ps1` 的阶段标题和构建输出。检查工作区状态、原生 DLL、FFmpeg 归档，以及日志中列出的 Host 或 Viewer 项目。 |
| 找不到工具或引擎 | `scripts/package-installers.ps1` 的工具选择参数，以及 RelaxPack 的[发布步骤](https://github.com/nanaminato/RelaxPack#publish-and-verify-a-tools-bundle)。 |
| ZIP 哈希、版本、提交或部署模式不匹配 | `packaging/relaxpack/Build-RoleCandidates.ps1` 的输入验证。检查角色 ZIP、同名 `.sha256`、角色元数据和 `-SourceRevision`。 |
| 编译或签名失败 | 查看 CLI 的 stderr（`code`、`message`、`diagnostic.path`），对照输出目录里的 `work/Host.json` 或 `work/Viewer.json`。先用同一个 CLI 运行 `validate PROJECT` 或 `plan --deployment PROJECT`。 |
| 交付文件校验失败 | `scripts/package-relaxpack-installers.ps1` 将 `work/candidates.json` 里的哈希和大小与根目录 EXE 比较。检查两处产物，再用新目录重跑。 |

用 `Get-Help ./scripts/package-installers.ps1 -Full` 查看工具选择和签名参数，使用 `Get-Help ./scripts/package-roles.ps1 -Full` 查看角色依赖参数。

标准 RelaxPack 安装包的桌面快捷方式默认不勾选。构建时给 `package-installers.ps1` 加上 `-DesktopShortcutByDefault`，即可让两个角色的全新安装默认勾选，用户仍可取消。静默安装未显式指定组件时也会采用包内默认值。升级时沿用已安装的组件选择。

交付目录根下有两份固定名称的 EXE、`SHA256SUMS.txt` 和 `candidates.json`。`work` 下是构建中间文件。标准包启用已安装应用登记、开始菜单、可选桌面快捷方式、完成页打开应用和 Viewer 的 `rdesk.exe` 别名。应用发布文件和设备配置继续分开存放。

默认生成未签名产物。需要 Authenticode 时，将 `-SignTool` 和 `-CertificateThumbprint` 传给 `package-installers.ps1`，可另外提供 RFC 3161 时间戳服务 `-TimestampUrl`。脚本在签名完成后生成校验文件，清单以 `AUTHENTICODE_SIGNED` 标出签名包。分发前应按 Windows Authenticode 策略验证签名链。

两个 Setup.exe 和安装对话框使用对应角色的图标。构建脚本从角色载荷标注的提交读取图标，避免混用当前工作区的品牌资源。

标准名称的框架依赖 Host 和 Viewer 已在 Windows Home 的干净标准账户中通过验收。静默安装未指定目录，确认了默认位置、显式选择桌面组件后的两类快捷方式、已安装应用登记、Viewer 的 `rdesk.exe` Shell 启动，以及缓存卸载后的清理。该次验收验证的是本地构建产物。

随后下载并校验了 `7a69831` 的四个标准 CI 安装包，两种部署模式各在独立的 Windows Home 标准账户中通过同一套验收。两轮还核对了应用版本、登记图标和安装大小，以及安装目录外数据的保留。CI 对照的两种迁移模式各通过 81 项检查，包含标准快捷方式和 Inno 回退。[标准交付与迁移报告](https://github.com/nanaminato/RelaxDesk/actions/runs/47117131627#artifacts)

使用干净的 Windows 标准账户复测交付目录。脚本会操作该账户的默认 RelaxDesk 目录、快捷方式、应用登记和 Viewer 别名。存在同名安装或登记时会停止。

```powershell
./packaging/relaxpack/Test-RoleUpgrade.ps1 -FreshOnly -VerifyStandardDelivery -NextCandidates build/release-installers -OutputDirectory build/standard-delivery-test
```

### RelaxPack 独立仓库迁移后的 Windows Home 实机验收

2026-12-05 在 Windows 11 Home x64（26H2，构建 26300.9974）的本机控制台验收了 RelaxDesk 提交 `fe54a057` 的四个标准安装包。安装前核对了 Host、Viewer 两种部署模式的 SHA-256，并用旧版登记的卸载程序移除了原有 Host 和 Viewer。[标准安装包 CI 产物](https://github.com/nanaminato/RelaxDesk/actions/runs/47526106655#artifacts)

| 部署模式 | 实机验收结果 |
| --- | --- |
| 框架依赖 | Host 和 Viewer 均在默认目录完成安装和卸载。核对了应用版本、开始菜单与桌面快捷方式、已安装应用登记和安装大小，并验证 Viewer 可通过 `rdesk.exe` 启动。卸载保留了安装目录外的测试数据。 |
| 自包含 | Host 和 Viewer 均成功安装并启动。操作者在 Host 批准连接，在 Viewer 看到远程画面，并确认对被控端记事本的鼠标点击和键盘输入均正常。Viewer 日志中的最后一条首帧记录走 Direct TCP，会话建立到首帧为 1,167 毫秒，为单次测量。 |

自包含版的两个缓存卸载器均返回成功。安装目录、开始菜单与桌面快捷方式、已安装应用登记和 Viewer 的 `rdesk.exe` 别名均已清除。两个卸载注册表子键仍存在，均无值或子键。本次实机连接与键鼠验收使用自包含版。

## 使用 Inno Setup 构建回退包

在 Windows x64 构建机的 PowerShell 中，从仓库根目录执行。准备 README 所列的 .NET SDK 和 C++20 工具链。两个打包脚本都要求当前提交已提交且工作区干净（`git status --short` 无输出）。便携包和安装器必须基于同一个提交。

### 准备 Inno Setup 7.1.1

打包前先找本机已有的 Inno Setup 7.1.1。可以用 `Get-Command ISCC.exe -ErrorAction SilentlyContinue` 查 PATH，再查看上次打包使用的目录、`C:\Program Files\Inno Setup 7` 或自定义工具目录，例如 `C:\Tools\Inno Setup 7`。找到符合下述校验要求的目录后，直接传给 `-CompilerDirectory`。同一台构建机可以重复使用这份安装，打包脚本每次都会校验编译器。

本机找不到符合要求的编译器时，再从 [Inno Setup 官方下载页](https://jrsoftware.org/inno-setup/downloads) 获取 7.1.1 x64，或从 [官方 7.1.1 发布页](https://github.com/jrsoftware/issrc/releases/tag/is-7_1_1) 的 Assets 选择 `innosetup-7.1.1-x64.exe`。直链返回 404 时，从发布页重新找到该资源。下载后先按[官方验签说明](https://jrsoftware.org/inno-setup/downloads/verify)核对发布者和签名，再安装到构建机上的指定目录。[CI 工作流](../../.github/workflows/session-admission-preview.yml)包含固定下载 SHA-256、验签和便携安装的完整示例。

将 `$compiler` 设为同时包含 `ISCC.exe` 和 `license.txt` 的目录。打包脚本会检查 `ISCC.exe --version` 为 `7.1.1`，且其 Authenticode 签名状态为 `Valid`、签名主体匹配 `Pyrsys B.V.`。如果当前环境无法获取通过校验的编译器，可以单独生成便携 ZIP，并说明 EXE 打包卡在编译器获取或验签。

### 生成 Host 和 Viewer

```powershell
$compiler = 'C:\Tools\Inno Setup 7' # 替换为实际目录
$rev = git rev-parse --short HEAD
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$roles = "build/roles-$rev-$stamp"
$installers = "build/installers-$rev-$stamp"

.\scripts\package-roles.ps1 -OutputDirectory $roles
.\scripts\package-exe-installers.ps1 -RoleDirectory $roles -CompilerDirectory $compiler -OutputDirectory $installers
```

Host 和 Viewer 角色包默认构建并包含 libjuice 1.7.6。两份包的清单都记录 DLL 的 SHA-256，并附上许可证及固定源码版本。包验证会分别从解包目录运行 `--ice-runtime-check`，通过各自的 DLL 收集一个回环候选。`-SkipIce` 可关闭 ICE 打包。

.NET 依赖模式为默认设置。明确要求自包含时给第一条命令加 `-SelfContained`，让 Host 和 Viewer 携带 .NET 运行时。Host 的特权服务和输入辅助进程按现有部署契约始终携带自己的运行时。第一步生成两个便携 ZIP 和对应的 `.sha256` 文件。已有同一提交的两个 ZIP 和校验文件时，可以把 `$roles` 指向该目录并直接做第二步。两个输出路径都必须是 `build/` 下尚不存在的目录。打包失败后重试时使用新的输出路径。

第一个脚本会缓存并校验 FFmpeg 9.1 Essentials ZIP。发布者网站下载失败时会尝试同一发布者的 GitHub Release，两处下载都必须通过同一个固定的 SHA-256 校验。离线构建可用 `-FfmpegArchive` 指定同一归档。FFmpeg 的许可证和构建说明随包附带。公开分发时还需安排可获得与该二进制对应的完整源码，参考 [FFmpeg 许可说明](https://ffmpeg.org/legal.html)。

第二步生成 `RelaxDesk-Host-Setup-x64.exe`、`RelaxDesk-Viewer-Setup-x64.exe`、各自的 `.sha256` 文件和 `installers.json`。交付时用 `installers.json` 核对版本、源码提交和 SHA-256。编译器的签名与产物的签名是两回事，当前脚本生成的 EXE 标记为 `UNSIGNED_EXPERIMENTAL`。

仅验证编译时，在第二条命令加 `-CheckOnly`，此时输出 `compile-check.json`。要验证安装、升级和卸载，可在专用测试账号下用 PowerShell 7 执行下列命令。测试会操作当前用户的应用条目、快捷方式和 Viewer 的 Win+R 命令，结果写入测试目录的 `result.json`。

```powershell
.\scripts\test-exe-installers.ps1 -InstallerDirectory $installers -OutputDirectory "build/installer-test-$rev-$stamp" -RunUserIntegration -SkipMachineServicePreview
```

## 发行限制

当前仍为实验版，代码签名、SmartScreen、不同 Home 设备和真实服务部署需分别确认，不把安装器自动化当作完整发行验收。旧候选包路径、哈希和逐次安装记录已移除；历史版本可从 Git 历史追溯。
