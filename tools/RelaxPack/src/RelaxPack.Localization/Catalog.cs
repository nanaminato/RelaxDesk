using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RelaxPack.Localization;

public sealed class Catalog
{
    public static IReadOnlyList<string> Languages { get; } = ["en-US", "zh-CN", "zh-TW", "ja-JP"];

    private static readonly Dictionary<string, string[]> Messages = new(StringComparer.Ordinal)
    {
        ["cliHelp"] = ["RelaxPack commands", "RelaxPack 命令", "RelaxPack 命令", "RelaxPack コマンド"],
        ["driverRebootRequired"] = ["Restart Windows and run the same operation again to verify the driver change.", "请重启 Windows 并重新执行相同操作，以验证驱动更改。", "請重新啟動 Windows，然後再次執行相同操作以驗證驅動程式變更。", "Windows を再起動し、同じ操作をもう一度実行してドライバーの変更を確認してください。"],
        ["cliDriverDeviceFailed"] = ["Could not read the Windows device or its current driver binding.", "无法读取 Windows 设备或其当前驱动绑定。", "無法讀取 Windows 裝置或其目前的驅動程式繫結。", "Windows デバイスまたは現在のドライバーバインドを読み取れませんでした。"],
        ["cliDriverInstallationFailed"] = ["Could not read the machine installation's driver state. Use an elevated terminal and check the product ID.", "无法读取机器级安装的驱动状态。请在提权终端中检查产品 ID。", "無法讀取系統層級安裝的驅動程式狀態。請在提升權限的終端中檢查產品 ID。", "全ユーザー向けインストールのドライバー状態を取得できませんでした。管理者権限の端末で製品 ID を確認してください。"],
        ["driverStoreIncomplete"] = ["Driver maintenance requires recovery. Keep the installation files and recovery records.", "驱动维护需要恢复。请保留安装文件及恢复记录。", "驅動程式維護需要復原。請保留安裝檔案及復原記錄。", "ドライバーの保守には復旧が必要です。インストールファイルと復旧記録を保持してください。"],
        ["driverOperationFailed"] = ["The driver operation failed.", "驱动操作失败。", "驅動程式操作失敗。", "ドライバーの操作に失敗しました。"],
        ["driverValidationUsage"] = ["Run this validation package without preview, repair, uninstall or registration options.", "请运行此验证包，并省略预览、修复、卸载或注册选项。", "請執行此驗證套件，並省略預覽、修復、解除安裝或註冊選項。", "この検証パッケージはプレビュー、修復、アンインストール、登録のオプションなしで実行してください。"],
        ["driverValidationFailed"] = ["Driver package verification failed.", "驱动包验证失败。", "驅動程式套件驗證失敗。", "ドライバーパッケージの検証に失敗しました。"],
        ["driverValidationCompleted"] = ["Selected driver packages passed verification. This validation package does not install software.", "所选驱动包已通过验证。此验证包不会安装软件。", "選取的驅動程式套件已通過驗證。此驗證套件不會安裝軟體。", "選択したドライバーパッケージの検証に合格しました。この検証パッケージはソフトウェアをインストールしません。"],
        ["cliDriverStoreFailed"] = ["Could not verify the driver package or query the Windows Driver Store on this computer.", "无法验证驱动包或查询本机 Windows Driver Store。", "無法驗證驅動程式套件或查詢本機 Windows Driver Store。", "ドライバーパッケージを検証できないか、この PC の Windows Driver Store を照会できませんでした。"],
        ["cliDriverInfInvalid"] = ["INF verification failed. Supply a Windows driver INF with a valid DriverVer and its trusted catalog in the same directory.", "INF 验证失败。请提供含有效 DriverVer 的 Windows 驱动 INF，并在同一目录放置其受信任的 Catalog。", "INF 驗證失敗。請提供含有效 DriverVer 的 Windows 驅動 INF，並在同一資料夾放置其受信任的 Catalog。", "INF の検証に失敗しました。有効な DriverVer を持つ Windows ドライバー INF と信頼されたカタログを同じフォルダーに配置してください。"],
        ["cliDriverPackageInvalid"] = ["Driver package verification failed. Check the INF, catalog, relative member paths, and SYS architecture.", "驱动包验证失败。请检查 INF、Catalog、成员相对路径和 SYS 架构。", "驅動程式套件驗證失敗。請檢查 INF、Catalog、成員相對路徑及 SYS 架構。", "ドライバーパッケージの検証に失敗しました。INF、カタログ、メンバーの相対パス、SYS のアーキテクチャを確認してください。"],
        ["cliUsage"] = ["Invalid command or argument count. Run relaxpack help.", "命令或参数数量无效。请运行 relaxpack help。", "命令或引數數量無效。請執行 relaxpack help。", "コマンドまたは引数の数が無効です。relaxpack help を実行してください。"],
        ["cliInvalidPackageDigest"] = ["Supply exactly 64 hexadecimal SHA-256 digits.", "请提供恰好 64 位十六进制 SHA-256。", "請提供恰好 64 位十六進位 SHA-256。", "SHA-256 を 64 桁の 16 進数で指定してください。"],
        ["cliPackageDigestMismatch"] = ["Installer SHA-256 mismatch (expected / actual).", "安装包 SHA-256 不匹配（预期值 / 实际值）。", "安裝套件 SHA-256 不符（預期值 / 實際值）。", "インストーラーの SHA-256 が一致しません（期待値 / 実際の値）。"],
        ["cliLanguageOption"] = ["Specify each language option once, with a value before the command.", "请在命令前为每个语言选项指定一个值，且不要重复。", "請在命令前為每個語言選項指定一個值，且請勿重複。", "言語オプションはコマンドの前に値を付けて一度ずつ指定してください。"],
        ["cliLanguageFile"] = ["Could not load the language file.", "无法加载语言文件。", "無法載入語言檔案。", "言語ファイルを読み込めませんでした。"],
        ["cliSourceDirectoryNotFound"] = ["Source directory not found. Supply an existing directory containing the files to package.", "找不到源目录。请指定包含待打包文件的现有目录。", "找不到來源資料夾。請指定包含待封裝檔案的現有資料夾。", "ソースフォルダーが見つかりません。パッケージ化するファイルを含む既存のフォルダーを指定してください。"],
        ["setupUsage"] = ["Usage", "用法", "用法", "使用方法"],
        ["setupReceiptOptions"] = ["User receipt uninstall requires --product-id and --directory. Machine receipt uninstall requires --product-id and either --silent or --gui, and uses the fixed Program Files directory.", "按用户收据卸载需指定 --product-id 和 --directory。按系统收据卸载需指定 --product-id 及 --silent 或 --gui，并使用固定的 Program Files 目录。", "依使用者收據解除安裝需指定 --product-id 和 --directory。依系統收據解除安裝需指定 --product-id 及 --silent 或 --gui，並使用固定的 Program Files 資料夾。", "ユーザーのレシートによるアンインストールには --product-id と --directory が必要です。全ユーザーの場合は --product-id と --silent または --gui を指定します。固定の Program Files フォルダーが使われます。"],
        ["setupModeOptions"] = ["Choose either --silent or --gui. Use --components only for install or upgrade.", "请选择 --silent 或 --gui。仅在安装或升级时使用 --components。", "請選擇 --silent 或 --gui。僅在安裝或升級時使用 --components。", "--silent または --gui のいずれかを選択してください。--components はインストールまたはアップグレード時のみ指定できます。"],
        ["setupRegistrationOptions"] = ["Use --register-app only when installing, upgrading or repairing.", "仅在安装、升级或修复时使用 --register-app。", "僅在安裝、升級或修復時使用 --register-app。", "--register-app はインストール、アップグレード、修復のいずれかで指定してください。"],
        ["setupPreviewOptions"] = ["Use --preview with the install flow and without --log.", "请在安装流程中使用 --preview，并省略 --log。", "請在安裝流程中使用 --preview，並省略 --log。", "--preview はインストール時に指定し、--log は省略してください。"],
        ["install"] = ["Install", "安装", "安裝", "インストール"],
        ["upgrade"] = ["Upgrade", "升级", "升級", "アップグレード"],
        ["reinstall"] = ["Reinstall", "重新安装", "重新安裝", "再インストール"],
        ["chooseMaintenance"] = ["This version is already installed. Choose an operation.", "已安装此版本。请选择操作。", "已安裝此版本。請選擇操作。", "このバージョンはインストール済みです。操作を選択してください。"],
        ["downgradeBlocked"] = ["A newer version is already installed.", "已安装更新的版本。", "已安裝較新的版本。", "より新しいバージョンが既にインストールされています。"],
        ["publisher"] = ["Publisher", "发布者", "發行者", "発行元"],
        ["scope"] = ["Installation scope", "安装范围", "安裝範圍", "インストール範囲"],
        ["allUsers"] = ["All users", "所有用户", "所有使用者", "すべてのユーザー"],
        ["currentUser"] = ["Current user", "当前用户", "目前使用者", "現在のユーザー"],
        ["installedVersion"] = ["Installed version", "已安装版本", "已安裝版本", "インストール済みバージョン"],
        ["repair"] = ["Repair", "修复", "修復", "修復"],
        ["uninstall"] = ["Uninstall", "卸载", "解除安裝", "アンインストール"],
        ["confirm"] = ["Continue? [y/N]", "是否继续？[y/N]", "是否繼續？[y/N]", "続行しますか？[y/N]"],
        ["confirmGui"] = ["Continue?", "是否继续？", "是否繼續？", "続行しますか？"],
        ["previewTitle"] = ["Preview", "预览", "預覽", "プレビュー"],
        ["previewComplete"] = ["Preview complete. No files were installed.", "预览已结束，未安装文件。", "預覽已結束，未安裝檔案。", "プレビューが完了しました。ファイルはインストールされていません。"],
        ["previewFiles"] = ["Files selected for installation", "选中的安装文件", "選取的安裝檔案", "インストール対象のファイル"],
        ["previewShortcuts"] = ["Shortcuts selected for installation", "选中的快捷方式", "選取的捷徑", "作成対象のショートカット"],
        ["confirmActions"] = ["Allow setup to run these packaged programs?", "允许安装器运行以下随包程序吗？", "允許安裝程式執行以下隨附程式嗎？", "以下の同梱プログラムの実行を許可しますか？"],
        ["actionsSilent"] = ["Silent setup requires --allow-actions for this package.", "此包的静默部署需指定 --allow-actions。", "此套件的靜默部署需指定 --allow-actions。", "このパッケージのサイレント実行には --allow-actions が必要です。"],
        ["machineConfirm"] = ["This package is installed for all users. Request administrator approval?", "此包面向所有用户安装。是否请求管理员授权？", "此套件供所有使用者使用。是否要求系統管理員授權？", "このパッケージはすべてのユーザー向けです。管理者の承認を要求しますか？"],
        ["machineUninstallConfirm"] = ["Removing this application for all users requires administrator approval. Request approval now?", "为所有用户卸载此应用需要管理员授权。是否现在请求授权？", "為所有使用者解除安裝此應用程式需要系統管理員授權。是否立即要求授權？", "すべてのユーザーからこのアプリを削除するには、管理者の承認が必要です。承認を要求しますか？"],
        ["machineSilent"] = ["Run silent all-users operations from an elevated process.", "请从已提权的进程执行面向所有用户的静默操作。", "請從已提升權限的程序執行適用於所有使用者的靜默操作。", "すべてのユーザーを対象とするサイレント操作は、管理者権限のプロセスから実行してください。"],
        ["selectDirectory"] = ["Installation directory", "安装目录", "安裝目錄", "インストール先"],
        ["browseParentDirectory"] = ["Browse parent…", "浏览上级目录…", "瀏覽上層資料夾…", "親フォルダーを選択…"],
        ["selectLanguage"] = ["Installer language", "安装器语言", "安裝程式語言", "セットアップの言語"],
        ["requireAbsoluteDirectory"] = ["Enter a full Windows directory path.", "请输入完整的 Windows 目录路径。", "請輸入完整的 Windows 目錄路徑。", "Windows フォルダーの完全なパスを入力してください。"],
        ["destinationOnLocalDrive"] = ["Choose a folder below the root of a local fixed drive.", "请在本地固定驱动器上选择一个子目录。", "請在本機固定磁碟機上選取一個子資料夾。", "ローカル固定ドライブのルートより下にあるフォルダーを選択してください。"],
        ["destinationOutsideInstallation"] = ["Choose a folder outside the existing RelaxPack installation.", "请选择现有 RelaxPack 安装目录之外的文件夹。", "請選取現有 RelaxPack 安裝資料夾以外的資料夾。", "既存の RelaxPack インストール先の外にあるフォルダーを選択してください。"],
        ["destinationOutsideMachineScope"] = ["Choose a user installation folder outside the machine installation directory.", "请在机器级安装目录之外选择用户级安装文件夹。", "請在電腦層級安裝資料夾以外選取使用者層級安裝資料夾。", "全ユーザー向けインストール先の外にあるユーザー用フォルダーを選択してください。"],
        ["continueButton"] = ["Continue", "继续", "繼續", "続行"],
        ["cancelButton"] = ["Cancel", "取消", "取消", "キャンセル"],
        ["closeButton"] = ["Close", "关闭", "關閉", "閉じる"],
        ["launchInstalled"] = ["Open application", "打开应用", "開啟應用程式", "アプリを開く"],
        ["previewLaunchHint"] = ["Preview does not open the application.", "预览不会打开应用。", "預覽不會開啟應用程式。", "プレビューではアプリを開きません。"],
        ["launchFailed"] = ["The application was installed but could not be opened.", "应用已安装，但无法打开。", "應用程式已安裝，但無法開啟。", "アプリはインストールされましたが、開けませんでした。"],
        ["allowActionsButton"] = ["Allow", "允许", "允許", "許可する"],
        ["includeComponent"] = ["Include", "选择", "選取", "追加する"],
        ["skipComponent"] = ["Skip", "跳过", "略過", "スキップ"],
        ["selectComponent"] = ["Install this optional component?", "是否安装此可选组件？", "是否安裝此選用元件？", "この追加コンポーネントをインストールしますか？"],
        ["acceptLicenseGui"] = ["Do you accept the license terms?", "是否接受许可条款？", "是否接受授權條款？", "ライセンス条項に同意しますか？"],
        ["licenseAcceptButton"] = ["Accept", "接受", "接受", "同意する"],
        ["licenseDeclineButton"] = ["Decline", "拒绝", "拒絕", "同意しない"],
        ["acceptLicenseConsole"] = ["Accept the license terms? [y/N]", "接受许可条款？[y/N]", "接受授權條款？[y/N]", "ライセンス条項に同意しますか？[y/N]"],
        ["acceptLicenseSilent"] = ["Silent setup requires --accept-license.", "静默安装需指定 --accept-license。", "靜默安裝需指定 --accept-license。", "サイレントセットアップには --accept-license が必要です。"],
        ["operationInProgress"] = ["Preparing files…", "正在准备文件…", "正在準備檔案…", "ファイルを準備しています…"],
        ["cancelInProgress"] = ["Cancelling and cleaning up…", "正在取消并清理…", "正在取消並清理…", "キャンセルして後処理しています…"],
        ["cancel"] = ["Operation canceled.", "操作已取消。", "操作已取消。", "操作をキャンセルしました。"],
        ["failed"] = ["Operation failed", "操作失败", "操作失敗", "操作に失敗しました"],
        ["logWriteFailed"] = ["The installation log could not be written and may be incomplete.", "无法写入安装日志，日志可能不完整。", "無法寫入安裝記錄，記錄可能不完整。", "インストール ログに書き込めなかったため、ログが不完全な可能性があります。"],
        ["fileInUse"] = ["A file is in use. Close the application and retry.", "文件正在使用。请关闭应用程序后重试。", "檔案正在使用中。請關閉應用程式後再試。", "ファイルは使用中です。アプリケーションを閉じてから再試行してください。"],
        ["insufficientDiskSpace"] = ["There is not enough disk space to prepare the installation files. Free up space and retry.", "磁盘空间不足，无法准备安装文件。请释放空间后重试。", "磁碟空間不足，無法準備安裝檔案。請釋放空間後再試。", "インストール ファイルを準備するための空き容量が不足しています。空き容量を増やして再試行してください。"],
        ["requiredDiskBytes"] = ["Required (bytes)", "所需空间（字节）", "所需空間（位元組）", "必要容量（バイト）"],
        ["availableDiskBytes"] = ["Available (bytes)", "可用空间（字节）", "可用空間（位元組）", "空き容量（バイト）"],
        ["transactionBusy"] = ["Another setup operation is using this installation directory. Wait for it to finish and retry.", "另一项安装操作正在使用此目录。请等待该操作结束后重试。", "另一項安裝操作正在使用此資料夾。請等候該操作完成後再試。", "別のセットアップ操作がこのフォルダーを使用しています。完了してから再試行してください。"],
        ["registryValueConflict"] = ["An existing registry value conflicts with this operation.", "现有注册表值与此操作冲突。", "現有登錄值與此操作衝突。", "既存のレジストリ値がこの操作と競合しています。"],
        ["registryDefaultValue"] = ["Default value", "默认值", "預設值", "既定値"],
        ["complete"] = ["Operation complete.", "操作已完成。", "操作已完成。", "操作が完了しました。"],
        ["runtimeRequired"] = ["Install the listed .NET runtimes and retry.", "请安装下列 .NET 运行时后重试。", "請安裝下列 .NET 執行階段後重試。", "以下の .NET ランタイムをインストールしてから再試行してください。"],
        ["runtimeExact"] = ["exact version", "精确版本", "精確版本", "厳密に一致するバージョン"],
        ["verified"] = ["Verified", "已校验", "已驗證", "検証済み"],
        ["ready"] = ["Project and source mappings are valid.", "项目与文件映射有效。", "專案與檔案對應有效。", "プロジェクトとファイルの割り当ては有効です。"],
        ["created"] = ["Project created.", "项目已创建。", "專案已建立。", "プロジェクトを作成しました。"],
        ["built"] = ["Package built.", "安装包已生成。", "安裝套件已建立。", "パッケージを作成しました。"]
    };
    private readonly int index;
    private readonly Dictionary<string, string>? external;
    private readonly IReadOnlyDictionary<string, string>? embedded;

    public Catalog(string? language = null, string? externalPath = null, IReadOnlyDictionary<string, string>? embedded = null)
    {
        this.embedded = embedded;
        string name = language ?? CultureInfo.CurrentUICulture.Name;
        index = Array.FindIndex(Languages.ToArray(), item => item.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index == -1)
        {
            string[] parts = name.ToLowerInvariant().Split('-');
            index = parts[0] switch
            {
                "zh" when parts.Any(part => part is "hant" or "hk" or "mo" or "tw") => 2,
                "zh" => 1,
                "ja" => 3,
                _ => 0
            };
        }
        if (externalPath is not null)
        {
            using var stream = File.OpenRead(externalPath);
            if (stream.Length > 1024 * 1024)
                throw new InvalidDataException("Language catalog exceeds 1 MiB.");
            external = JsonSerializer.Deserialize(stream, CatalogJson.Default.DictionaryStringString);
        }
    }

    public string DefaultLanguage => Languages[index];

    public string this[string key] => external is not null && external.TryGetValue(key, out string? value)
        && !string.IsNullOrWhiteSpace(value) ? value
        : embedded is not null && embedded.TryGetValue(key, out string? translated) ? translated
        : Messages[key][index];
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class CatalogJson : JsonSerializerContext;
