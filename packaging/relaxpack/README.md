# RelaxPack 安装包构建与验收

## 常规安装包构建

按[标准安装包构建说明](../../docs/guides/EXE-INSTALLERS.md#从源码构建标准-relaxpack-安装包)检出工具，再从 RelaxDesk 根目录运行。常规打包入口使用 RelaxPack，生成两个 Setup.exe、`SHA256SUMS.txt` 和 `candidates.json`。标准出包 CI 使用同一入口，校验两种部署模式的安装包并上传产物。Inno 对照 CI 继续生成迁移套件和测试报告。

```powershell
./scripts/package-roles.ps1 -OutputDirectory build/release-roles
./scripts/package-installers.ps1 -RoleDirectory build/release-roles -OutputDirectory build/release-installers -RelaxPackSourceDirectory build/RelaxPack
```

签名时传入 `-SignTool` 和 `-CertificateThumbprint`，需要时间戳时再传入 `-TimestampUrl`。输出清单记录签名完成后的文件哈希。重打历史角色 ZIP 时，可用 `-SourceRevision` 指定载荷清单中的完整提交 SHA。

需要回退或打包包含虚拟麦克风驱动的角色时，提供已验证的 Inno Setup 7.1.1 编译器目录，使用另一个输出目录。历史预览版工作流仍保留原有发布规则。

```powershell
./scripts/package-installers.ps1 -RoleDirectory build/release-roles -OutputDirectory build/inno-installers -UseInno -CompilerDirectory C:/Tools/Inno-7.1.1
```

## 从角色 ZIP 构建候选包

按常规安装包构建步骤检出并构建 RelaxPack。如果已有同一提交的 Host 和 Viewer 角色 ZIP 及其 `.sha256` 文件，可从同一载荷直接构建两个 RelaxPack 候选包。

```powershell
.\packaging\relaxpack\Build-RoleCandidates.ps1 -RoleDirectory build/release-roles -OutputDirectory build/relaxpack-role-candidates -Cli build/RelaxPack/src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll -Engine build/RelaxPack/out/engine/RelaxPack.Bootstrapper.exe
```

脚本默认要求角色包源提交匹配当前 HEAD。复测历史发布时可用 `-SourceRevision` 指定完整 SHA。脚本检查 ZIP 校验和、内部文件收据、角色与版本一致性，并生成 `candidates.json`，其中记录源 ZIP 哈希、源码提交、编译耗时、生成的 EXE 大小和哈希。原始发布版本保留在清单与角色载荷中。安装引擎使用角色包的数值文件版本判断升级顺序。候选包用于隔离目录测试，内容包含角色文件，但尚未部署快捷方式、运行别名和 SCM 变更。

`Build-RoleCandidates.ps1` 会逐个检查角色入口的发布方式和架构，并在 `candidates.json` 中记录各应用及其运行时要求。Host Service 和 ElevatedInput 必须是 x64 自包含发布。非单文件的自包含应用还要包含 x64 的本地 hostfxr、hostpolicy、CoreCLR 和托管核心库。生成的安装先决条件取自实际 Framework-dependent 载荷。所有 win-x64 角色候选包都使用 x64 Bootstrapper，包括从工具目录自动发现引擎的构建。

使用 Bootstrapper 0.1.9 或更新版本时，可加 `-Compression solidBrotli` 生成发行压缩候选包。默认仍为 `optimal`，所选档位会写入 `candidates.json`。[同源压缩对照](COMPRESSION-BENCHMARK.md)说明如何比较安装包体积和安装开销。

使用 Bootstrapper 0.1.10 或更新版本时，可选 `-Compression solidBrotliDedup`，对同一固实组内完全相同的文件去重。基础组和每个组件独立去重，保留原有的组件选择行为和所有安装路径。

## 升级与卸载

用两个版本的候选输出执行完整的角色升级验收。测试只使用新建的隔离目录，结果保存到 `upgrade-results.json`。

```powershell
.\packaging\relaxpack\Test-RoleUpgrade.ps1 -PreviousCandidates build/relaxpack-old -NextCandidates build/relaxpack-new -OutputDirectory build/relaxpack-upgrade-check
```

每个角色依次验证静默安装、锁定文件时拒绝升级、成功升级、阻止降级、修复缺少的角色元数据、静默卸载及安装目录外的测试数据保留。修复后，脚本还会从安装目录运行 Host、HostShell 和 Viewer 的 `--version`，并把实际输出写入报告。这项检查覆盖程序启动和版本匹配。

对候选包启用 Windows「已安装的应用」登记时，向 `Build-RoleCandidates.ps1` 传入 `-RegisterInstalledApp`。用普通 Windows 账户运行升级验收，旧版使用未启用登记的包，新版使用启用了登记的包，并向 `Test-RoleUpgrade.ps1` 传入 `-VerifyInstalledApps`。脚本检查现有登记冲突、已安装版本、卸载命令和缓存引擎哈希，再用缓存引擎静默卸载并检查登记值删除。

向构建脚本传入 `-CreateShortcuts` 可为每个角色创建开始菜单和桌面快捷方式。开始菜单链接进入与 Inno 相同的 `RelaxDesk` 文件夹。候选链接名带有 `(RelaxPack candidate)`，分别指向 HostShell 和 Viewer。验收脚本的 `-VerifyShortcuts` 会核对实际 Windows 链接目标及卸载清理，可与 `-VerifyInstalledApps` 同时使用。

`-OfferLaunchAfterInstall` 为两个角色配置安装完成页的可选启动入口，使用各自的 HostShell 或 Viewer。该入口仅在非提权的图形安装成功后显示。静默部署跳过此步骤。

同时传入 `-OptionalDesktopShortcut` 可将桌面快捷方式设为默认不选中的组件。使用 `-VerifyInstalledSize` 核对应用登记的安装大小。

用 `-RegisterViewerRunAlias` 构建的 Viewer 候选包通过 HKCU App Paths 登记 `relaxpack-rdesk.exe`。用 `-VerifyViewerRunAlias` 验收时，脚本核对别名目标，用 Windows Shell 按名称运行一次 `--version`，并检查卸载清除了候选别名且保留原有 `rdesk.exe` 登记。

验证正式别名时，可另外指定 `-ViewerRunAlias rdesk.exe`。候选清单会在 Viewer 条目中记录选定的别名。应先使用迁移预检确认当前用户和系统范围内的别名状态。

## 图形安装与完成页

在非提权的 Windows Home 测试账号中，使用带 `-OfferLaunchAfterInstall -CreateShortcuts -OptionalDesktopShortcut -RegisterInstalledApp` 的候选包。下面的命令从候选清单定位 Viewer 并复核哈希，然后打开实际安装界面。使用本机独立测试目录，并先确认该目录不存在。

```powershell
$candidateRoot = (Resolve-Path build/relaxpack-role-candidates).Path
$viewer = Get-Content (Join-Path $candidateRoot 'candidates.json') -Raw |
    ConvertFrom-Json | Where-Object role -CEQ viewer
$setup = Join-Path $candidateRoot $viewer.setup
if ((Get-FileHash -LiteralPath $setup).Hash -cne $viewer.sha256) { throw 'Viewer candidate checksum mismatch' }
$target = Join-Path $PWD 'build/home-viewer-graphical-install'
if (Test-Path -LiteralPath $target) { throw 'Choose an unused install directory' }
& $setup --gui --directory $target --language zh-CN --log "$target.log"
```

选中桌面组件并完成安装。单击「打开应用」，确认出现 Viewer 窗口，并在任务管理器中核对进程映像来自测试目录。退出 Viewer 后，从 Windows「已安装的应用」启动卸载，检查已安装应用登记、开始菜单链接、桌面链接和测试安装目录均已清理。

## Inno 迁移与回退

迁移验收前从目标 Windows 账户运行 `./packaging/relaxpack/Get-RoleMigrationState.ps1`。输出 JSON 按角色列出当前用户的安装登记和 Inno 收据根路径。Viewer 的 `viewerRunAliases` 列出当前用户和系统范围的 `rdesk.exe` 与 `relaxpack-rdesk.exe` 登记。空数组表示未找到别名键，`target: null` 表示键存在但没有默认目标值，仍需在验收前核对。静默候选包可能未启用已安装应用登记，因此 `NO_REGISTRATION` 仍须结合目标目录和收据判断。脚本执行只读查询。

在专用 Windows Home 测试账号中，用同一组角色 ZIP 构建 Inno 和 RelaxPack 产物，再从仓库根目录运行以下命令。测试用虚构连接历史触发 Viewer 导入，核对切换前后的偏好与设备库哈希。遇到既有安装、快捷方式、运行别名或 Viewer 夹具文件时，脚本会在安装前停止。测试会留下供核对的 Viewer 数据。

```powershell
./scripts/test-exe-installers.ps1 -InstallerDirectory build/comparison-inno -OutputDirectory build/home-inno-migration -RunUserIntegration -SkipMachineServicePreview -RelaxPackCandidates build/comparison-relaxpack -VerifyViewerPreferencesMigration
```

也可下载对应模式的 `relaxpack-migration-kit-*`，解压后将 `-InstallerDirectory` 指向其中的 `migration-kit/inno`，将 `-RelaxPackCandidates` 指向 `comparison-relaxpack-migration`。套件的旧版和新版安装器由相同角色 ZIP 构建，RelaxPack Viewer 启用了正式 `rdesk.exe` 别名。[迁移套件](https://github.com/nanaminato/RelaxDesk/actions/runs/47113762182#artifacts)

用同版载荷比较两套安装器。升级、回退和卸载后核对 Viewer 偏好、设备库、快捷方式和 `rdesk.exe`。

两套安装器出包后，用下面的命令生成逐角色的体积和编译耗时对照 JSON。脚本会核对源提交、角色 ZIP 的 SHA-256、版本、签名策略和实际 EXE 的哈希与字节数。两项计时均包含进程启动，排除角色 ZIP 验证、解压和外部产物核验。Inno 计时覆盖 ISCC 调用。RelaxPack 计时覆盖完整 CLI 调用，包含写出内置校验和清单。旧版 Inno 清单没有计时字段，报告中的 Inno 耗时会是 null。

```powershell
.\packaging\relaxpack\Compare-RoleInstallers.ps1 -RelaxPackManifest build/relaxpack-role-candidates/candidates.json -InnoManifest build/inno-installers/installers.json
```

## 未测试

Windows 设置中的应用图标和安装大小需人工核对。发布前复测 Windows 10/11 Home 的首次安装、启动和安装内存、升级、静默卸载、应用启动、正式别名、外部数据保留和旧版迁移。签名、干净环境、ARM64 和真实服务操作见[压缩对照](COMPRESSION-BENCHMARK.md)。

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
