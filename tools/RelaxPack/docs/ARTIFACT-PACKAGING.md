# RelaxPack 产物打包设计

RelaxPack 面向 Agent 和 CI，将一个或多个已构建的 Windows 产物目录打包成安装程序。应用的构建、发布及依赖还原由上游负责。

## 发行模式

- 默认发行包包含预编译 CLI、可选使用的 Studio 和同架构的 Native AOT Bootstrapper。CLI 需要 .NET 11 Runtime，Studio 需要 .NET 11 Desktop Runtime。构建 RelaxPack 源码仍需要 SDK。
- 使用 `publish-tools.ps1 -SelfContained` 可生成内含运行时的可选发行包。两种发行包共用同一个原生 Bootstrapper，生成的 Setup 对目标应用运行时的要求由配置决定。
- Windows x64 和 ARM64 CI 默认发布并验证依赖运行时的发行包。手动运行工作流时可额外发布并验证自包含包。首版使用已配置运行时的 Windows 环境验收。

## 第一阶段

- 保留现有 JSON 配置、编译器和安装事务。多应用通过 sources 映射和显式的快捷方式、服务及启动配置表达。
- CLI 的 init 从目录生成配置。调用者可用 --entry 选择目录内的 EXE 并推断相邻 runtimeconfig 声明的框架。Studio 的目录导入继续使用同一配置模型，可显式导入 EXE 的运行时要求。分析过程只读产物。
- 移除源码项目检查、导入和发布。旧 CLI 调用返回 USAGE 和迁移提示。测试脚本在调用 RelaxPack 前自行构建测试产物。
- compile PROJECT OUTPUT 从 CLI 所在目录或发行包的 engine 目录查找 Bootstrapper。保留 compile PROJECT ENGINE OUTPUT 供现有脚本固定引擎版本。沿用输出目录必须为空缺路径的规则。
- 添加机器可读 capabilities，用于发现命令和配置版本。保留现有命令的 JSON 形状、诊断与退出码。

## 后续验收

扩展多目录扫描和候选程序报告，补齐配置及命令输出的版本化契约。使用现有部署计划说明安装副作用，继续验证静默安装、升级、修复和卸载，并保留最终用户的图形安装界面。

在已配置所需 .NET Runtime 的 Windows 环境解压默认发行包，用普通目录验证 init、validate、plan、compile 和包哈希检查，随后执行静默生命周期。扩展矩阵至 WPF 自包含、.NET Framework、原生 EXE、多应用和 Windows 服务。固定无签名输入和引擎进行两次打包并比较 SHA-256，签名产物独立验收。RelaxDesk 的验证配方位于 RelaxPack 目录外，并单独验证源码导出能构建。
