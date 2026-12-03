; RelaxDesk-owned installer recipe. Inno Setup is an external build tool.
#ifdef MachineHost
#if Role != "Host"
#error MachineHost applies only to the Host installer
#endif
#endif
#define ViewerRunKey "Software\Microsoft\Windows\CurrentVersion\App Paths\rdesk.exe"
#define ViewerRunEntry "Viewer\rdesk.exe"
[Setup]
#ifdef MachineHost
AppId=RelaxDesk.Host.Machine
#else
AppId=RelaxDesk.{#Role}
#endif
AppName={#Title}
AppVersion={#AppVersion}
AppPublisher=RelaxDesk
#ifdef MachineHost
DefaultDirName={commonpf64}\RelaxDesk\Host
DisableDirPage=yes
PrivilegesRequired=admin
#else
DefaultDirName={localappdata}\Programs\RelaxDesk\{#Role}
PrivilegesRequired=lowest
#endif
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
SetupArchitecture=x64
MinVersion=10.0
WizardStyle=modern
ShowLanguageDialog=auto
DisableWelcomePage=no
Compression=lzma2/normal
SolidCompression=yes
OutputDir={#OutputDirectory}
OutputBaseFilename=RelaxDesk-{#Role}-Setup-x64
VersionInfoVersion={#FileVersion}
UninstallDisplayName={#Title}
UninstallDisplayIcon={app}\{#Release}\{#Entry}
UninstallLogMode=overwrite
CloseApplications=no
RestartApplications=no
RestartIfNeededByRun=no
SetupMutex=Local\RelaxDesk.Setup.{#Role}

[Languages]
Name: english; MessagesFile: "compiler:Default.isl"
Name: chinesesimplified; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: japanese; MessagesFile: "compiler:Languages\Japanese.isl"
Name: french; MessagesFile: "compiler:Languages\French.isl"
Name: spanish; MessagesFile: "compiler:Languages\Spanish.isl"

[CustomMessages]
english.ErrLocalDriveRoot=Choose a folder on a local drive, not a drive root.
chinesesimplified.ErrLocalDriveRoot=请选择本机非根目录。
japanese.ErrLocalDriveRoot=ローカル ドライブ上のフォルダーを選択してください。ドライブのルートは使用できません。
french.ErrLocalDriveRoot=Choisissez un dossier sur un lecteur local, pas la racine d'un lecteur.
spanish.ErrLocalDriveRoot=Elige una carpeta en una unidad local, no la raíz de una unidad.

english.ErrReparsePath=The installation folder contains links or an unusual path. Choose a normal local folder.
chinesesimplified.ErrReparsePath=安装目录含链接或异常路径，请选择普通本机目录。
japanese.ErrReparsePath=インストール先にリンクまたは異常なパスが含まれています。通常のローカル フォルダーを選択してください。
french.ErrReparsePath=Le dossier d'installation contient des liens ou un chemin inhabituel. Choisissez un dossier local normal.
spanish.ErrReparsePath=La carpeta de instalación contiene vínculos o una ruta anómala. Elige una carpeta local normal.

english.ErrInstalledElsewhere=RelaxDesk is already installed in another folder. Uninstall it from Apps first.
chinesesimplified.ErrInstalledElsewhere=已安装在其他目录，请先使用应用列表中的卸载入口。
japanese.ErrInstalledElsewhere=RelaxDesk は別のフォルダーにインストールされています。先にアプリ一覧からアンインストールしてください。
french.ErrInstalledElsewhere=RelaxDesk est déjà installé dans un autre dossier. Désinstallez-le d'abord depuis Applications.
spanish.ErrInstalledElsewhere=RelaxDesk ya está instalado en otra carpeta. Desinstálalo primero desde Aplicaciones.

english.ErrModifiedInstall=Existing program files or installation records were modified. Back them up and restore them first; the installer will not overwrite this content.
chinesesimplified.ErrModifiedInstall=已有程序文件或安装记录被修改。请先备份并恢复，安装器不会覆盖这些内容。
japanese.ErrModifiedInstall=既存のプログラム ファイルまたはインストール記録が変更されています。先にバックアップして復元してください。インストーラーはこの内容を上書きしません。
french.ErrModifiedInstall=Des fichiers de programme ou des enregistrements d'installation existants ont été modifiés. Sauvegardez-les et restaurez-les d'abord ; l'installateur ne les remplacera pas.
spanish.ErrModifiedInstall=Se han modificado archivos de programa o registros de instalación existentes. Haz una copia y restáuralos primero; el instalador no sobrescribirá ese contenido.

english.ErrForeignDirectory=This folder contains files that this installer does not manage. Choose an empty folder.
chinesesimplified.ErrForeignDirectory=此目录包含非本安装器管理的文件，请选择空目录。
japanese.ErrForeignDirectory=このフォルダーにはこのインストーラーが管理しないファイルがあります。空のフォルダーを選択してください。
french.ErrForeignDirectory=Ce dossier contient des fichiers que cet installateur ne gère pas. Choisissez un dossier vide.
spanish.ErrForeignDirectory=Esta carpeta contiene archivos que este instalador no gestiona. Elige una carpeta vacía.

english.ErrCloseApp=Close %1 in this installation folder before continuing. The installer will not end shared sessions.
chinesesimplified.ErrCloseApp=请先关闭此安装目录中的 %1，再继续。安装器不会结束共享会话。
japanese.ErrCloseApp=このインストール先の %1 を閉じてから続行してください。インストーラーは共有セッションを終了しません。
french.ErrCloseApp=Fermez %1 dans ce dossier d'installation avant de continuer. L'installateur ne mettra pas fin aux sessions partagées.
spanish.ErrCloseApp=Cierra %1 en esta carpeta de instalación antes de continuar. El instalador no finalizará las sesiones compartidas.

english.ErrShortcutConflict=A shortcut with the same name exists but is not owned by this installation. Check it first.
chinesesimplified.ErrShortcutConflict=同名快捷方式已存在且不属于此安装，请先检查。
japanese.ErrShortcutConflict=同じ名前のショートカットが存在しますが、このインストールのものではありません。先に確認してください。
french.ErrShortcutConflict=Un raccourci du même nom existe mais n'appartient pas à cette installation. Vérifiez-le d'abord.
spanish.ErrShortcutConflict=Existe un acceso directo con el mismo nombre pero no pertenece a esta instalación. Compruébalo primero.

english.ErrRunAliasConflict=The run command rdesk is registered by another program. Check the existing registration first; the installer will not overwrite it.
chinesesimplified.ErrRunAliasConflict=运行命令 rdesk 已被其他程序注册。请先检查现有注册项，安装器不会覆盖它。
japanese.ErrRunAliasConflict=実行コマンド rdesk は別のプログラムに登録されています。既存の登録を確認してください。インストーラーは上書きしません。
french.ErrRunAliasConflict=La commande d'exécution rdesk est enregistrée par un autre programme. Vérifiez l'enregistrement existant ; l'installateur ne le remplacera pas.
spanish.ErrRunAliasConflict=El comando de ejecución rdesk está registrado por otro programa. Comprueba el registro existente; el instalador no lo sobrescribirá.

english.ErrPostInstallVerify=Post-install verification failed. Keep the installation log and do not start the app.
chinesesimplified.ErrPostInstallVerify=安装后校验失败；请保留安装日志，不要启动应用。
japanese.ErrPostInstallVerify=インストール後の検証に失敗しました。インストール ログを保存し、アプリを起動しないでください。
french.ErrPostInstallVerify=La vérification après installation a échoué. Conservez le journal d'installation et ne démarrez pas l'application.
spanish.ErrPostInstallVerify=La verificación posterior a la instalación ha fallado. Conserva el registro de instalación y no inicies la aplicación.

english.ErrRecordShortcut=Could not confirm the shortcuts created by the installer. Keep the installation log.
chinesesimplified.ErrRecordShortcut=无法确认安装器创建的快捷方式。请保留安装日志。
japanese.ErrRecordShortcut=インストーラーが作成したショートカットを確認できませんでした。インストール ログを保存してください。
french.ErrRecordShortcut=Impossible de confirmer les raccourcis créés par l'installateur. Conservez le journal d'installation.
spanish.ErrRecordShortcut=No se pudieron confirmar los accesos directos creados por el instalador. Conserva el registro de instalación.

english.ErrPruneOldVersion=The new version is installed, but old program files could not be removed. Close RelaxDesk and run the installer again.
chinesesimplified.ErrPruneOldVersion=新版已安装，但暂时无法清理旧版程序。请关闭 RelaxDesk 后重新运行安装包。
japanese.ErrPruneOldVersion=新しいバージョンはインストールされましたが、古いプログラムを削除できませんでした。RelaxDesk を閉じてインストーラーを再実行してください。
french.ErrPruneOldVersion=La nouvelle version est installée, mais les anciens fichiers n'ont pas pu être supprimés. Fermez RelaxDesk et relancez l'installateur.
spanish.ErrPruneOldVersion=La nueva versión está instalada, pero no se pudieron eliminar los archivos antiguos. Cierra RelaxDesk y vuelve a ejecutar el instalador.

english.ErrUpdateInstallRecord=The new version is installed, but the installation record could not be updated. Run the installer again.
chinesesimplified.ErrUpdateInstallRecord=新版已安装，但无法更新安装记录。请重新运行安装包。
japanese.ErrUpdateInstallRecord=新しいバージョンはインストールされましたが、インストール記録を更新できませんでした。インストーラーを再実行してください。
french.ErrUpdateInstallRecord=La nouvelle version est installée, mais l'enregistrement d'installation n'a pas pu être mis à jour. Relancez l'installateur.
spanish.ErrUpdateInstallRecord=La nueva versión está instalada, pero no se pudo actualizar el registro de instalación. Vuelve a ejecutar el instalador.

english.ErrUninstallModified=Program files, shortcuts or installation records were modified, so uninstall stopped to preserve them. Back up and restore them, then try again.
chinesesimplified.ErrUninstallModified=文件、快捷方式或安装记录已修改，已停止卸载以保留内容。请备份并恢复后重试。
japanese.ErrUninstallModified=ファイル、ショートカット、またはインストール記録が変更されたため、内容を保持するためにアンインストールを停止しました。バックアップして復元した後、再試行してください。
french.ErrUninstallModified=Des fichiers, raccourcis ou enregistrements d'installation ont été modifiés ; la désinstallation s'est arrêtée pour les préserver. Sauvegardez-les, restaurez-les, puis réessayez.
spanish.ErrUninstallModified=Se han modificado archivos, accesos directos o registros de instalación, así que la desinstalación se detuvo para conservarlos. Haz una copia, restáuralos y vuelve a intentarlo.

english.ErrUninstallAliasModified=The run command rdesk was modified, so uninstall stopped to preserve the existing registration. Check it and try again.
chinesesimplified.ErrUninstallAliasModified=运行命令 rdesk 已被修改，已停止卸载以保留现有注册。请检查后重试。
japanese.ErrUninstallAliasModified=実行コマンド rdesk が変更されたため、既存の登録を保持するためにアンインストールを停止しました。確認して再試行してください。
french.ErrUninstallAliasModified=La commande d'exécution rdesk a été modifiée ; la désinstallation s'est arrêtée pour préserver l'enregistrement existant. Vérifiez-la et réessayez.
spanish.ErrUninstallAliasModified=El comando de ejecución rdesk se ha modificado, así que la desinstalación se detuvo para conservar el registro existente. Compruébalo y vuelve a intentarlo.

english.ErrUninstallCloseApp=Close %1 in this installation folder first.
chinesesimplified.ErrUninstallCloseApp=请先关闭此安装目录中的 %1。
japanese.ErrUninstallCloseApp=このインストール先の %1 を先に閉じてください。
french.ErrUninstallCloseApp=Fermez d'abord %1 dans ce dossier d'installation.
spanish.ErrUninstallCloseApp=Cierra primero %1 en esta carpeta de instalación.

english.ErrUninstallScope=Could not safely determine the uninstall scope, so no files were deleted. Keep the log and inspect it.
chinesesimplified.ErrUninstallScope=无法安全确认卸载范围，未删除文件。请保留日志并检查。
japanese.ErrUninstallScope=アンインストール範囲を安全に確認できないため、ファイルを削除しませんでした。ログを保存して確認してください。
french.ErrUninstallScope=Impossible de déterminer la portée de la désinstallation en toute sécurité ; aucun fichier n'a été supprimé. Conservez le journal et vérifiez-le.
spanish.ErrUninstallScope=No se pudo determinar el alcance de la desinstalación de forma segura, así que no se eliminó ningún archivo. Conserva el registro y revísalo.

english.ErrUninstallCleanup=Could not clean up the program, so uninstall stopped. Close RelaxDesk and try again.
chinesesimplified.ErrUninstallCleanup=无法清理程序，已停止卸载。请关闭 RelaxDesk 后重试。
japanese.ErrUninstallCleanup=プログラムをクリーンアップできないため、アンインストールを停止しました。RelaxDesk を閉じて再試行してください。
french.ErrUninstallCleanup=Impossible de nettoyer le programme ; la désinstallation s'est arrêtée. Fermez RelaxDesk et réessayez.
spanish.ErrUninstallCleanup=No se pudo limpiar el programa, así que la desinstalación se detuvo. Cierra RelaxDesk y vuelve a intentarlo.

english.ErrMicrophoneUninstall=Windows could not remove the RelaxDesk virtual microphone. The Host installation was retained so you can retry.
chinesesimplified.ErrMicrophoneUninstall=Windows 无法移除 RelaxDesk 虚拟麦克风。Host 安装已保留，可重试卸载。
japanese.ErrMicrophoneUninstall=Windows が RelaxDesk 仮想マイクを削除できませんでした。再試行できるように Host のインストールを保持しました。
french.ErrMicrophoneUninstall=Windows n’a pas pu supprimer le microphone virtuel RelaxDesk. L’installation de Host a été conservée pour permettre une nouvelle tentative.
spanish.ErrMicrophoneUninstall=Windows no pudo quitar el micrófono virtual de RelaxDesk. Se conservó la instalación de Host para que pueda volver a intentarlo.

english.ErrMicrophoneUninstallRestart=Restart Windows, then run the Host uninstaller again to finish removing the virtual microphone.
chinesesimplified.ErrMicrophoneUninstallRestart=请重启 Windows，再运行 Host 卸载程序以完成虚拟麦克风移除。
japanese.ErrMicrophoneUninstallRestart=Windows を再起動し、Host のアンインストーラーを再実行して仮想マイクの削除を完了してください。
french.ErrMicrophoneUninstallRestart=Redémarrez Windows, puis relancez la désinstallation de Host pour terminer la suppression du microphone virtuel.
spanish.ErrMicrophoneUninstallRestart=Reinicie Windows y vuelva a ejecutar el desinstalador de Host para terminar de quitar el micrófono virtual.

english.ErrMachineHostDirectory=This Host installer requires the default RelaxDesk Host folder under Program Files.
chinesesimplified.ErrMachineHostDirectory=此 Host 安装包必须安装到 Program Files 下的默认 RelaxDesk Host 目录。
japanese.ErrMachineHostDirectory=この Host インストーラーは Program Files 内の既定の RelaxDesk Host フォルダーにインストールする必要があります。
french.ErrMachineHostDirectory=Ce programme d’installation de Host exige le dossier RelaxDesk Host par défaut dans Program Files.
spanish.ErrMachineHostDirectory=Este instalador de Host requiere la carpeta predeterminada de RelaxDesk Host en Program Files.

english.ErrRemoveShortcut=Could not remove a verified shortcut.
chinesesimplified.ErrRemoveShortcut=无法移除已确认的快捷方式。
japanese.ErrRemoveShortcut=確認済みのショートカットを削除できませんでした。
french.ErrRemoveShortcut=Impossible de supprimer un raccourci vérifié.
spanish.ErrRemoveShortcut=No se pudo quitar un acceso directo verificado.

english.ErrRunAliasChanged=The registration for the run command rdesk changed.
chinesesimplified.ErrRunAliasChanged=运行命令 rdesk 的注册已变化。
japanese.ErrRunAliasChanged=実行コマンド rdesk の登録が変更されました。
french.ErrRunAliasChanged=L'enregistrement de la commande d'exécution rdesk a changé.
spanish.ErrRunAliasChanged=El registro del comando de ejecución rdesk ha cambiado.

english.ErrRunAliasCleanup=Could not remove the current-user registration for rdesk.
chinesesimplified.ErrRunAliasCleanup=无法清除 rdesk 的当前用户注册。
japanese.ErrRunAliasCleanup=rdesk の現在のユーザーの登録を削除できませんでした。
french.ErrRunAliasCleanup=Impossible de supprimer l'enregistrement utilisateur actuel de rdesk.
spanish.ErrRunAliasCleanup=No se pudo quitar el registro del usuario actual para rdesk.

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; Flags: checkedonce

[Files]
Source: "{#Payload}\*"; DestDir: "{app}\{#Release}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Receipt}"; DestDir: "{app}\receipts"; DestName: "{#Release}.hashes"; Flags: ignoreversion
Source: "{#CompilerLicense}"; DestDir: "{app}\receipts\{#Release}"; DestName: "InnoSetup-LICENSE.txt"; Flags: ignoreversion

[Registry]
Root: HKA; Subkey: "Software\RelaxDesk\Installations\{#Role}"; ValueType: string; ValueName: "Root"; ValueData: "{app}"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKA; Subkey: "Software\RelaxDesk\Installations\{#Role}"; ValueType: string; ValueName: "Receipts"; ValueData: "{code:GetReceiptIndex}"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKA; Subkey: "Software\RelaxDesk\Installations\{#Role}"; ValueType: string; ValueName: "Shortcuts"; ValueData: ""; Flags: createvalueifdoesntexist uninsdeletevalue uninsdeletekeyifempty

#if Role == "Viewer"
Root: HKCU; Subkey: "{#ViewerRunKey}"; ValueType: string; ValueData: "{app}\{#Release}\{#ViewerRunEntry}"; Flags: uninsdeletevalue uninsdeletekeyifempty
#endif

[Icons]
Name: "{autoprograms}\RelaxDesk\{#Title}"; Filename: "{app}\{#Release}\{#Entry}"; WorkingDir: "{app}\{#Release}"
Name: "{autodesktop}\{#Title}"; Filename: "{app}\{#Release}\{#Entry}"; WorkingDir: "{app}\{#Release}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#Release}\{#Entry}"; Description: "{cm:LaunchProgram,{#Title}}"; WorkingDir: "{app}\{#Release}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const Registration = 'Software\RelaxDesk\Installations\{#Role}';
var ReceiptIndex, PreviousDesktopHash: String;
    TreeEntries: Integer;

function CM(Key: String): String;
begin
  Result := ExpandConstant('{cm:' + Key + '}');
end;

function NativeAttributes(Path: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function NativeLastError: LongWord;
  external 'GetLastError@kernel32.dll stdcall';

function Canonical(Path: String): String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Path));
end;

function Child(Path, Root: String): Boolean;
begin
  Result := Pos(Uppercase(AddBackslash(Root)), Uppercase(Path)) = 1;
end;

function NoReparse(Path: String): Boolean;
var Parent: String; A, Error: LongWord;
begin
  Result := False;
  if Copy(Path, 2, 1) <> ':' then exit;
  while Length(Path) > 2 do begin
    A := NativeAttributes('\\?\' + Path);
    if A = $FFFFFFFF then begin
      Error := NativeLastError;
      if (Error <> 2) and (Error <> 3) then exit;
    end;
    if (A <> $FFFFFFFF) and ((A and $400) <> 0) then exit;
    Parent := ExtractFileDir(Path);
    if Parent = Path then break;
    Path := Parent;
  end;
  Result := True;
end;

function CheckTree(Root: String): Boolean;
var F: TFindRec; Path: String;
begin
  Result := False;
  if not NoReparse(Root) then exit;
  if FindFirst(AddBackslash(Root) + '*', F) then begin
    try
      repeat
        if (F.Name <> '.') and (F.Name <> '..') then begin
          TreeEntries := TreeEntries + 1;
          if (TreeEntries > 20000) or ((F.Attributes and $400) <> 0) then exit;
          Path := AddBackslash(Root) + F.Name;
          if ((F.Attributes and $10) <> 0) and not CheckTree(Path) then exit;
        end;
      until not FindNext(F);
    finally FindClose(F); end;
  end else if DirExists(Root) then exit;
  Result := True;
end;

function NonEmpty(Root: String): Boolean;
var F: TFindRec;
begin
  Result := False;
  if FindFirst(AddBackslash(Root) + '*', F) then begin
    try repeat
      if (F.Name <> '.') and (F.Name <> '..') then begin Result := True; exit; end;
    until not FindNext(F);
    finally FindClose(F); end;
  end else if DirExists(Root) then Result := True;
end;

function Token(var Text: String; Separator: String): String;
var P: Integer;
begin
  P := Pos(Separator, Text);
  if P = 0 then begin Result := Text; Text := ''; end
  else begin Result := Copy(Text, 1, P - 1); Delete(Text, 1, P); end;
end;

function Hex(Text: String; Size: Integer): Boolean;
var I: Integer;
begin
  Result := False;
  if Length(Text) <> Size then exit;
  for I := 1 to Length(Text) do
    if Pos(Lowercase(Copy(Text, I, 1)), '0123456789abcdef') = 0 then exit;
  Result := True;
end;

function SafeRelative(Path: String): Boolean;
var Part: String;
begin
  Result := False;
  if (Length(Path) < 1) or (Length(Path) > 512) or (Path[1] = '\') or
     (Pos(':', Path) > 0) or (Pos('/', Path) > 0) then exit;
  while Path <> '' do begin
    Part := Token(Path, '\');
    if (Part = '') or (Part = '.') or (Part = '..') or (Trim(Part) <> Part) or
       (Copy(Part, Length(Part), 1) = '.') then exit;
  end;
  Result := True;
end;

function VerifyReceipts(Root, Index, RequiredRelease: String): Boolean;
var Item, Release, Digest, ReceiptPath, Line, Expected, Relative, Path: String;
    Lines: TArrayOfString; I, Count: Integer; FoundRequired, FoundHelper: Boolean;
begin
  Result := False; Count := 0; FoundRequired := RequiredRelease = '';
  if Index = '' then exit;
  while Index <> '' do begin
    Count := Count + 1; if Count > 32 then exit;
    Item := Token(Index, ';'); Release := Token(Item, '='); Digest := Item;
    if (Copy(Release, 1, 4) <> 'app-') or not Hex(Copy(Release, 5, 32), 32) or
       (Length(Release) <> 36) or not Hex(Digest, 64) then exit;
    ReceiptPath := AddBackslash(Root) + 'receipts\' + Release + '.hashes';
    if not NoReparse(ReceiptPath) or not FileExists(ReceiptPath) then exit;
    if Lowercase(GetSHA256OfFile(ReceiptPath)) <> Lowercase(Digest) then exit;
    if not LoadStringsFromFile(ReceiptPath, Lines) then exit;
    if (GetArrayLength(Lines) < 1) or (GetArrayLength(Lines) > 10000) then exit;
    FoundHelper := False;
    for I := 0 to GetArrayLength(Lines) - 1 do begin
      Line := Lines[I]; Expected := Token(Line, #9); Relative := Line;
      if not Hex(Expected, 64) or not SafeRelative(Relative) then exit;
      if (Pos(Release + '\', Relative) <> 1) and
         (Relative <> 'receipts\' + Release + '\InnoSetup-LICENSE.txt') then exit;
      Path := Canonical(AddBackslash(Root) + Relative);
      if not Child(Path, Root) or not NoReparse(Path) then exit;
      if DirExists(Path) then exit;
      if (Release = RequiredRelease) and not FileExists(Path) then exit;
      if FileExists(Path) and (Lowercase(GetSHA256OfFile(Path)) <> Lowercase(Expected)) then exit;
      if CompareText(Relative, Release + '\Host\RelaxDesk.Host.exe') = 0 then FoundHelper := True;
    end;
    if Release = RequiredRelease then begin
#ifdef MachineHost
      if not FoundHelper then exit;
#endif
      FoundRequired := True;
    end;
  end;
  Result := FoundRequired;
end;

function Running(Root: String): Boolean;
var Locator, Services, Processes, P: Variant; I: Integer; Path: String;
begin
  Result := True;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Services := Locator.ConnectServer('', 'root\CIMV2');
    Processes := Services.ExecQuery('{#ProcessQuery}');
    for I := 0 to Processes.Count - 1 do begin
      P := Processes.ItemIndex(I);
      if VarIsNull(P.ExecutablePath) or VarIsEmpty(P.ExecutablePath) then exit;
      Path := P.ExecutablePath;
      if (Path = '') or Child(Canonical(Path), Root) then exit;
    end;
    Result := False;
  except Log('Cannot establish application process ownership.'); end;
end;

function ShortcutPath(Index: Integer): String;
begin
  if Index = 0 then Result := ExpandConstant('{autoprograms}\RelaxDesk\{#Title}.lnk')
  else Result := ExpandConstant('{autodesktop}\{#Title}.lnk');
end;

function OwnedShortcuts(Root, Index, KeepRelease: String): Boolean;
var Shell, Link: Variant; Shortcut, Item, Release, Remaining, RecordText, KeyRelease,
    MenuHash, DesktopHash, Digest, Target, Arguments: String;
    I: Integer; Owned, HasHashes: Boolean;
begin
  Result := False;
  HasHashes := RegQueryStringValue(HKA, Registration, 'Shortcuts', RecordText) and (RecordText <> '');
  if HasHashes then begin
    KeyRelease := Token(RecordText, ':');
    MenuHash := Token(RecordText, ':');
    DesktopHash := RecordText;
    if (Pos(KeyRelease + '=', Index) = 0) or not Hex(MenuHash, 64) or
       ((DesktopHash <> '') and not Hex(DesktopHash, 64)) then exit;
  end;
  for I := 0 to 1 do begin
    Shortcut := ShortcutPath(I);
    if not NoReparse(Shortcut) or DirExists(Shortcut) then exit;
    if FileExists(Shortcut) then begin
      if HasHashes then begin
        if I = 0 then Digest := MenuHash else Digest := DesktopHash;
        Owned := (Digest <> '') and (CompareText(Digest, GetSHA256OfFile(Shortcut)) = 0);
        Release := KeyRelease;
      end else begin
        // Compatibility for packages made before shortcut receipts.
        if Index = '' then exit;
        Shell := CreateOleObject('WScript.Shell');
        Link := Shell.CreateShortcut(Shortcut); Remaining := Index; Owned := False;
        Target := Link.TargetPath;
        Arguments := Link.Arguments;
        while Remaining <> '' do begin
          Item := Token(Remaining, ';'); Release := Token(Item, '=');
          if (CompareText(Target, AddBackslash(Root) + Release + '\{#Entry}') = 0) and
             (Arguments = '') then begin Owned := True; break; end;
        end;
      end;
      if not Owned then begin Log('Shortcut ownership check failed: ' + Shortcut); exit; end;
      if (KeepRelease <> '') and (CompareText(Release, KeepRelease) <> 0) then
        if not DeleteFile(Shortcut) then exit;
    end;
  end;
  Result := True;
end;

function RecordShortcuts: Boolean;
var Menu, Desktop, MenuHash, DesktopHash: String;
begin
  Result := False;
  Menu := ShortcutPath(0); Desktop := ShortcutPath(1);
  if not NoReparse(Menu) or not NoReparse(Desktop) or not FileExists(Menu) then exit;
  MenuHash := GetSHA256OfFile(Menu);
  if not Hex(MenuHash, 64) then exit;
  if WizardIsTaskSelected('desktopicon') then begin
    if not FileExists(Desktop) then exit;
    DesktopHash := GetSHA256OfFile(Desktop);
    if not Hex(DesktopHash, 64) then exit;
  end else if FileExists(Desktop) then begin
    // With the task unselected, Inno leaves the old link alone. Only remove
    // the exact file verified before installation, never a newly added link.
    if (PreviousDesktopHash = '') or
       (CompareText(PreviousDesktopHash, GetSHA256OfFile(Desktop)) <> 0) or
       not DeleteFile(Desktop) then exit;
  end;
  Result := RegWriteStringValue(HKA, Registration, 'Shortcuts', '{#Release}:' + MenuHash + ':' + DesktopHash);
end;

// Releases before the English display-name migration used Chinese shortcut
// names. Remove only links whose target is inside this installation root, so
// upgrading does not leave a broken duplicate after old releases are pruned.
function RemoveLegacyShortcuts(Root: String): Boolean;
var I: Integer; LegacyName, Shortcut, Target: String; Shell, Link: Variant;
begin
  Result := False;
  LegacyName := 'RelaxDesk ' + #$88AB + #$63A7 + #$7AEF;
  #if Role == "Viewer"
  LegacyName := 'RelaxDesk ' + #$8FDE + #$63A5 + #$7AEF;
  #endif
  for I := 0 to 1 do begin
    if I = 0 then Shortcut := ExpandConstant('{autoprograms}\RelaxDesk\' + LegacyName + '.lnk')
    else Shortcut := ExpandConstant('{autodesktop}\' + LegacyName + '.lnk');
    if not FileExists(Shortcut) then continue;
    if not NoReparse(Shortcut) then exit;
    try
      Shell := CreateOleObject('WScript.Shell');
      Link := Shell.CreateShortcut(Shortcut);
      Target := Link.TargetPath;
      if (Target = '') or not Child(Canonical(Target), Root) then continue;
      if not DeleteFile(Shortcut) then exit;
    except
      // Unreadable or unowned links are left untouched.
    end;
  end;
  Result := True;
end;

#if Role == "Viewer"
function EmptyViewerRunAliasKey: Boolean;
var Names: TArrayOfString;
begin
  { RelaxPack removes the target value and leaves the container key. }
  Result := RegGetValueNames(HKCU, '{#ViewerRunKey}', Names) and (GetArrayLength(Names) = 0) and
    RegGetSubkeyNames(HKCU, '{#ViewerRunKey}', Names) and (GetArrayLength(Names) = 0);
end;

function OwnedViewerRunAlias(Root, Index: String): Boolean;
var Target, Item, Release: String;
begin
  Result := not RegKeyExists(HKCU, '{#ViewerRunKey}');
  if Result then exit;
  if not RegQueryStringValue(HKCU, '{#ViewerRunKey}', '', Target) then exit;
  while Index <> '' do begin
    Item := Token(Index, ';'); Release := Token(Item, '=');
    if (CompareText(Target, AddBackslash(Root) + Release + '\{#ViewerRunEntry}') = 0) or
       (CompareText(Target, AddBackslash(Root) + Release + '\{#Entry}') = 0) then begin
      Result := True; exit;
    end;
  end;
end;
#endif

function GetReceiptIndex(Param: String): String;
begin Result := ReceiptIndex; end;

procedure RemoveEmptyParents(Path, Root: String);
begin
  Path := ExtractFileDir(Path);
  while Child(Path, Root) do begin
    if not NoReparse(Path) or not RemoveDir(Path) then exit;
    Path := ExtractFileDir(Path);
  end;
end;

function PruneReleases(Root, Index, KeepRelease: String; RemoveReceipts: Boolean): Boolean;
var Item, Release, ReceiptPath, Line, Expected, Path: String;
    Lines: TArrayOfString; I: Integer;
begin
  Result := False;
  while Index <> '' do begin
    Item := Token(Index, ';'); Release := Token(Item, '=');
    if CompareText(Release, KeepRelease) <> 0 then begin
      ReceiptPath := AddBackslash(Root) + 'receipts\' + Release + '.hashes';
      if RemoveReceipts then begin
        if FileExists(ReceiptPath) then begin
          if not NoReparse(ReceiptPath) then exit;
          if Lowercase(GetSHA256OfFile(ReceiptPath)) <> Lowercase(Item) then exit;
          if not DeleteFile(ReceiptPath) then Log('Could not remove superseded receipt: ' + ReceiptPath);
        end;
      end else begin
        if not NoReparse(ReceiptPath) or not FileExists(ReceiptPath) then exit;
        if Lowercase(GetSHA256OfFile(ReceiptPath)) <> Lowercase(Item) then exit;
        if not LoadStringsFromFile(ReceiptPath, Lines) then exit;
        for I := 0 to GetArrayLength(Lines) - 1 do begin
          Line := Lines[I]; Expected := Token(Line, #9);
          if not SafeRelative(Line) or ((Pos(Release + '\', Line) <> 1) and
             (Line <> 'receipts\' + Release + '\InnoSetup-LICENSE.txt')) then exit;
          Path := Canonical(AddBackslash(Root) + Line);
          if not Child(Path, Root) or not NoReparse(Path) or DirExists(Path) then exit;
          if FileExists(Path) then begin
            if Lowercase(GetSHA256OfFile(Path)) <> Lowercase(Expected) then exit;
            if not DeleteFile(Path) then exit;
          end;
          RemoveEmptyParents(Path, Root);
        end;
      end;
    end;
  end;
  Result := True;
end;

#ifdef MachineHost
function VerifyHostRuntime(Directory, Relative: String; Files: TStringList): Boolean;
var F: TFindRec; Entry: String;
begin
  Result := False;
  if not NoReparse(Directory) or not FindFirst(AddBackslash(Directory) + '*', F) then exit;
  try
    repeat
      if (F.Name <> '.') and (F.Name <> '..') then begin
        if (F.Attributes and $400) <> 0 then exit;
        Entry := Relative + F.Name;
        if (F.Attributes and $10) <> 0 then begin
          if not VerifyHostRuntime(AddBackslash(Directory) + F.Name, AddBackslash(Entry), Files) then exit;
        end else if Files.IndexOf(Entry) < 0 then exit;
      end;
    until not FindNext(F);
  finally FindClose(F); end;
  Result := True;
end;

function HostRuntimeInReceipt(PackageRoot: String): Boolean;
var Release, ReceiptPath, Line, IgnoreHash, Prefix: String;
    Lines: TArrayOfString; Files: TStringList; I: Integer;
begin
  Result := False;
  Release := ExtractFileName(PackageRoot);
  ReceiptPath := AddBackslash(ExtractFileDir(PackageRoot)) + 'receipts\' + Release + '.hashes';
  if not LoadStringsFromFile(ReceiptPath, Lines) then exit;
  Prefix := Release + '\Host\';
  Files := TStringList.Create;
  try
    Files.Sorted := True;
    for I := 0 to GetArrayLength(Lines) - 1 do begin
      Line := Lines[I]; IgnoreHash := Token(Line, #9);
      if Pos(Prefix, Line) = 1 then Files.Add(Copy(Line, Length(Prefix) + 1, Length(Line)));
    end;
    Result := VerifyHostRuntime(AddBackslash(PackageRoot) + 'Host', '', Files);
  finally Files.Free; end;
end;

function RemoveInstalledMicrophone(PackageRoot: String): String;
var Helper: String; ExitCode: Integer;
begin
  Result := CM('ErrMicrophoneUninstall');
  if not HostRuntimeInReceipt(PackageRoot) then exit;
  Helper := PackageRoot + '\Host\RelaxDesk.Host.exe';
  if not Exec(Helper, '--virtual-microphone-uninstall "' + PackageRoot + '"',
      PackageRoot + '\Host', SW_HIDE, ewWaitUntilTerminated, ExitCode) then exit;
  if ExitCode = 3010 then Result := CM('ErrMicrophoneUninstallRestart')
  else if ExitCode = 0 then Result := '';
end;

function PrepareMicrophoneUpgrade(Root, Existing: String): String;
var PriorRelease, DriverRoot: String;
begin
  Result := '';
  if Existing = '' then exit;
  Result := CM('ErrModifiedInstall');
  if Pos(';', Existing) <> 0 then exit;
  PriorRelease := Token(Existing, '=');
  if not VerifyReceipts(Root, PriorRelease + '=' + Existing, PriorRelease) then exit;
  DriverRoot := AddBackslash(Root) + PriorRelease + '\VirtualMicrophoneDriver\RelaxDeskVirtualMicrophone.';
  if not FileExists(DriverRoot + 'cat') or not FileExists(DriverRoot + 'inf') or
     not FileExists(DriverRoot + 'sys') then exit;
  if (CompareText(GetSHA256OfFile(DriverRoot + 'cat'), '{#MicrophoneCatalogHash}') = 0) and
     (CompareText(GetSHA256OfFile(DriverRoot + 'inf'), '{#MicrophoneInfHash}') = 0) and
     (CompareText(GetSHA256OfFile(DriverRoot + 'sys'), '{#MicrophoneSysHash}') = 0) then begin
    Result := '';
    exit;
  end;
  Result := RemoveInstalledMicrophone(AddBackslash(Root) + PriorRelease);
end;
#endif

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Root, Previous, Existing: String;
begin
  Result := ''; Root := Canonical(ExpandConstant('{app}'));
#ifdef MachineHost
  if CompareText(Root, Canonical(ExpandConstant('{commonpf64}\RelaxDesk\Host'))) <> 0 then begin
    Result := CM('ErrMachineHostDirectory'); exit;
  end;
#endif
  if (Length(Root) < 4) or (Copy(Root, 2, 1) <> ':') then begin Result := CM('ErrLocalDriveRoot'); exit; end;
  TreeEntries := 0;
  if not CheckTree(Root) then begin Result := CM('ErrReparsePath'); exit; end;
  if RegQueryStringValue(HKA, Registration, 'Root', Previous) then begin
    if CompareText(Canonical(Previous), Root) <> 0 then begin Result := CM('ErrInstalledElsewhere'); exit; end;
    if not RegQueryStringValue(HKA, Registration, 'Receipts', Existing) or not VerifyReceipts(Root, Existing, '') then begin Result := CM('ErrModifiedInstall'); exit; end;
  end else if NonEmpty(Root) then begin Result := CM('ErrForeignDirectory'); exit; end;
  if Running(Root) then begin Result := ExpandConstant('{cm:ErrCloseApp,{#Title}}'); exit; end;
  if not OwnedShortcuts(Root, Existing, '') then begin Result := CM('ErrShortcutConflict'); exit; end;
#ifdef MachineHost
  Result := PrepareMicrophoneUpgrade(Root, Existing);
  if Result <> '' then exit;
#endif
#if Role == "Viewer"
  if (not OwnedViewerRunAlias(Root, Existing) and not EmptyViewerRunAliasKey) or
     (not RegValueExists(HKCU, '{#ViewerRunKey}', '') and
       (RegKeyExists(HKLM64, '{#ViewerRunKey}') or RegKeyExists(HKLM32, '{#ViewerRunKey}'))) then begin
    Result := CM('ErrRunAliasConflict'); exit;
  end;
#endif
  PreviousDesktopHash := '';
  if FileExists(ShortcutPath(1)) then PreviousDesktopHash := GetSHA256OfFile(ShortcutPath(1));
  ReceiptIndex := Existing;
  if Pos('{#Release}=', ReceiptIndex) = 0 then begin
    if ReceiptIndex <> '' then ReceiptIndex := ReceiptIndex + ';';
    ReceiptIndex := ReceiptIndex + '{#Release}={#ReceiptHash}';
  end;
end;

procedure CurStepChanged(Step: TSetupStep);
var Root, Current: String;
begin
  if Step = ssPostInstall then begin
    Root := Canonical(ExpandConstant('{app}'));
    Current := '{#Release}={#ReceiptHash}';
    if not VerifyReceipts(Root, ReceiptIndex, '{#Release}') then
      RaiseException(CM('ErrPostInstallVerify'));
    if not RecordShortcuts then RaiseException(CM('ErrRecordShortcut'));
    if not RemoveLegacyShortcuts(Root) then Log('A legacy shortcut could not be removed.');
    if (ReceiptIndex <> Current) then begin
      if Running(Root) or not OwnedShortcuts(Root, ReceiptIndex, '{#Release}') or
         not PruneReleases(Root, ReceiptIndex, '{#Release}', False) then
        RaiseException(CM('ErrPruneOldVersion'));
      if not RegWriteStringValue(HKA, Registration, 'Receipts', Current) then
        RaiseException(CM('ErrUpdateInstallRecord'));
      PruneReleases(Root, ReceiptIndex, '{#Release}', True);
      ReceiptIndex := Current;
    end;
  end;
end;

function InitializeUninstall: Boolean;
var Root, Registered, Index: String;
begin
  Result := False; Root := Canonical(ExpandConstant('{app}')); TreeEntries := 0;
  try
    if not CheckTree(Root) or not RegQueryStringValue(HKA, Registration, 'Root', Registered) or
       (CompareText(Canonical(Registered), Root) <> 0) or
       not RegQueryStringValue(HKA, Registration, 'Receipts', Index) or
       not VerifyReceipts(Root, Index, '') or not OwnedShortcuts(Root, Index, '') then begin
      SuppressibleMsgBox(CM('ErrUninstallModified'), mbError, MB_OK, IDOK); exit;
    end;
#if Role == "Viewer"
    if not OwnedViewerRunAlias(Root, Index) then begin
      SuppressibleMsgBox(CM('ErrUninstallAliasModified'), mbError, MB_OK, IDOK); exit;
    end;
#endif
    if Running(Root) then begin SuppressibleMsgBox(ExpandConstant('{cm:ErrUninstallCloseApp,{#Title}}'), mbError, MB_OK, IDOK); exit; end;
    Result := True;
  except SuppressibleMsgBox(CM('ErrUninstallScope'), mbError, MB_OK, IDOK); end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var Root, Index, Shortcut, DriverError: String; I: Integer;
begin
  if Step = usUninstall then begin
    Root := Canonical(ExpandConstant('{app}'));
    if not RegQueryStringValue(HKA, Registration, 'Receipts', Index) or
       not VerifyReceipts(Root, Index, '') or
       not OwnedShortcuts(Root, Index, '') or Running(Root) then
      RaiseException(CM('ErrUninstallCleanup'));
#ifdef MachineHost
    if (CompareText(Root, Canonical(ExpandConstant('{commonpf64}\RelaxDesk\Host'))) <> 0) or
       not VerifyReceipts(Root, Index, '{#Release}') then
      RaiseException(CM('ErrUninstallScope'));
    DriverError := RemoveInstalledMicrophone(AddBackslash(Root) + '{#Release}');
    if DriverError <> '' then RaiseException(DriverError);
#endif
    if not PruneReleases(Root, Index, '', False) then
      RaiseException(CM('ErrUninstallCleanup'));
    // An overwritten Inno log may omit payload files reused on same-version
    // reinstall. The verified receipt owns both current and older files.
    PruneReleases(Root, Index, '', True);
    if NoReparse(AddBackslash(Root) + 'receipts') then
      RemoveDir(AddBackslash(Root) + 'receipts'); // empty only; never discard unrecognized files
    for I := 0 to 1 do begin
      Shortcut := ShortcutPath(I);
      if not NoReparse(Shortcut) or (FileExists(Shortcut) and not DeleteFile(Shortcut)) then
        RaiseException(CM('ErrRemoveShortcut'));
    end;
#if Role == "Viewer"
    if not OwnedViewerRunAlias(Root, Index) then
      RaiseException(CM('ErrRunAliasChanged'));
    if RegKeyExists(HKCU, '{#ViewerRunKey}') then begin
      if not RegDeleteValue(HKCU, '{#ViewerRunKey}', '') then
        RaiseException(CM('ErrRunAliasCleanup'));
      RegDeleteKeyIfEmpty(HKCU, '{#ViewerRunKey}');
    end;
#endif
    RegDeleteValue(HKA, Registration, 'Shortcuts');
    RegDeleteValue(HKA, Registration, 'Receipts');
    RegDeleteValue(HKA, Registration, 'Root');
    RegDeleteKeyIfEmpty(HKA, Registration);
  end;
end;
