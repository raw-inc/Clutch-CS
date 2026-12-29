# 配布物を作成する

[ドキュメント一覧](../README.md) · [開発環境とビルド](build.md) · [バージョン管理](versioning.md)

配布物には Installer、CoreService、ClientHost、Updater、CLI、ライセンス表記を含めます。
`linux-arm` 以外では、通信キャプチャ用の SignalCapture も同梱します。
ビルド用の環境は[開発環境とビルド](build.md)に従って用意してください。
発行ツールの実行には、SDKに加えて .NET Runtime 11.0.1 以降の11.0系が必要です。`dotnet --list-runtimes` の `Microsoft.NETCore.App` を確認し、不足している場合は[.NET Runtime](https://dotnet.microsoft.com/download/dotnet/11.0)をインストールしてください。

Windows・Linux の x64 版は、AVX2 を利用できる環境で導入・更新を検証してください。仮想マシンを使う場合は、ゲスト OS からも AVX2 を利用できることを確認してください。

## Windows の配布物を生成する

[バージョン管理](versioning.md)に従ってリリースするバージョンを設定し、リポジトリのルートから実行してください。出力先には、まだ存在しないフォルダーを指定してください。

~~~powershell
./installer/New-InstallPackage.ps1 -OutputRoot 'C:/build/Clutch-CS-win-x64' -ReleaseId 'v1.0.0' -Version '1.0.0' -RuntimeIdentifier win-x64
~~~

全コンポーネントに指定したバージョンが付けられます。`-Version` を省略した場合は `Version.props` の値を使用します。
CoreService と ClientHost には更新用プログラムも同梱され、ファイルのハッシュがマニフェストに記録されます。

~~~text
Clutch-CS-win-x64/
  Clutch-CS-Setup.exe
  files/
    README.md
    core/
      Clutch-CS.CoreService.exe
    client/
      Clutch-CS.ClientHost.exe
    updater/
    cli/
    installer/
    LICENSE
    THIRD-PARTY-NOTICES.txt
~~~

配布するときは、フォルダー全体を ZIP にまとめてください。
起動用 EXE は `files` 内の本体を相対パスで読み込むため、EXE だけを別の場所へ移動しないでください。

## ネイティブライブラリを用意する

SQLiteは、`Directory.Packages.props`で指定したNuGetの`SQLite`パッケージから取得します。
`Microsoft.Data.Sqlite.Core`と`SQLitePCLRaw.config.e_sqlite3`を組み合わせ、対象OS・CPUに対応するライブラリをSQLiteを使うコンポーネントへ同梱します。SQLiteを別途インストールしたり、DLLを手動で差し替えたりする必要はありません。
依存パッケージを更新する場合は、組込み拡張・公開API・外部キー制約などの既定動作を確認し、`installer/ThirdParty`とWeb UIのライセンス一覧も更新してください。

Skia は、DNG SDK と piex を無効にした固定版のソースからビルドします。
初回のビルドには Git、Python 3.9 以降、C++ ツールチェーン、Ninja が必要です。
Debian 13 では `git`、`python3`、`clang`、`build-essential`、`ninja-build`、`zlib1g-dev`、`libfontconfig-dev`、`libgl-dev` を用意してください。
Linux・macOS では `python3`、Windows では `python` を優先し、利用できない場合はもう一方を探します。
使用する Python を固定する場合は、`New-InstallPackage.ps1` または `Build-NativeSkia.ps1` に `-PythonPath` で実行ファイルを指定してください。指定した Python が使えない場合は処理を中止します。

生成済みの Skia ライブラリを再利用する場合は、対応するビルド記録があるフォルダーを `-NativeSkiaDirectory` に指定してください。
版・対象 OS・ハッシュ・ビルド記録が一致しない場合は配布物を生成しません。

## 公開ソースから生成する場合

公開ソースからも、前述のコマンドで配布物を生成できます。
必要なツールとアナライザーの取得については、[開発環境とビルド](build.md#公開ソース-zip-からビルドする)を参照してください。

## 対応するソースを生成する

バイナリと同じコミットから、ソース ZIP とチェックサムを生成してください。
作業ツリーに未コミットの変更がある場合は生成できません。

~~~powershell
./installer/New-SourcePackage.ps1 -OutputDirectory 'C:/build/release' -ReleaseId 'v1.0.0' -Revision HEAD
~~~

ZIP にはコミットされたソースと `SOURCE-INFO.json` が入り、Git 履歴・未追跡ファイル・ローカル設定は入りません。
配布時には、そのバイナリに対応するソースとライセンス表記も提供してください。

## Debian 13 amd64 の配布物を生成する

[Debian 用ワークフロー](../../.github/workflows/debian.yml)は単独で手動実行できます。選択したコミットと `Version.props` から検証用の `.deb`、対応するソース ZIP と各 SHA-256 を作成し、`validation-linux-amd64` に保存します。タグ作成・Release 公開・ブランチ同期は行いません。Windows の検証とは独立しています。

ローカルでは AVX2 対応の Linux x64 上で、上記のネイティブビルド環境、指定の .NET SDK と wasm-tools、Node.js 24、PowerShell 7、dpkg、lintian を用意し、クリーンなチェックアウトで実行してください。次は製品版 `0.6.1-alpha` の例です。

```bash
npm ci --ignore-scripts
tag=v0.6.1-alpha
revision=$(git rev-parse HEAD)
runtime=11.0.1
pwsh -NoProfile -File installer/New-InstallPackage.ps1 -Debian -RuntimeIdentifier linux-x64 \
    -OutputRoot "$PWD/artifacts/linux-kit" -ReleaseId "$tag" -Version "${tag#v}" -RuntimeVersion "$runtime"
node installer/debian-package.mjs artifacts/linux-kit artifacts/debian "$tag" "$revision" "$runtime"
pwsh -NoProfile -File installer/New-SourcePackage.ps1 -OutputDirectory "$PWD/artifacts/debian" -ReleaseId "$tag" -Revision "$revision"
lintian artifacts/debian/*.deb
```

`-Debian` はデータファイルの権限をマニフェスト生成前に確定します。パッケージ作成時には Skia、各コンポーネント、重複排除した Updater、`fleet-release.json`、版、コミットを照合します。作成後に strip やファイルの置換を行わないでください。Debian の版は `v0.6.1-alpha` を `0.6.1~alpha-1`、`v0.6.1` を `0.6.1-1` と表記します。製品版やアセンブリ版は変えません。対象と依存関係は[導入ガイド](../guides/debian-package.md)を参照してください。

## GitHub Release

ブランチは git-flow に沿って、次の手順で運用してください。

1. 機能変更は `develop` から `feature/<変更内容>` を作成し、PR で `develop` へ統合してください。
2. リリース時は `develop` から、同じリポジトリに `release/vx.y.z` または `release/vx.y.z-<接尾辞>` を作成してください。`Version.props` もリリースするバージョンに揃えてください。
3. リリースブランチを PR で `main` へ統合してください。[Release ワークフロー](../../.github/workflows/release.yml)がマージ後のコミットをビルド・試験し、ビルドと配布物の生成・保存が成功すると Windows インストーラー ZIP、対応ソース ZIP、それぞれのチェックサムを添付した Release を公開します。
4. Release の公開が成功すると、CI が公開対象の `main` のマージコミットを `develop` へ自動で取り込みます。取り込み結果は `Sync released main into develop` ジョブの Summary で確認してください。

たとえば、`release/v1.2.3` は正式版のタグ `v1.2.3`、`release/v1.2.3-rc.1` はプレリリースのタグ `v1.2.3-rc.1` になります。CI はブランチ名から `release/v` を除いたバージョンをビルドに使用します。タグは CI が作成するため、先に作成する必要はありません。

既定では Windows と対応ソースの 4 点を公開します。Linux の導入、更新、切り戻し、実サービスを検証し、lintian の指摘を確認したうえで、公開対象の版から `release.yml` の `RELEASE_LINUX_AMD64` を `'true'` に変更してください。同じマージコミット、製品版、ランタイム版で `release-linux-amd64` を生成し、`.deb` と `.deb.sha256` を含む 6 点を必須にします。取得失敗や照合不一致の場合はそのまま停止します。再実行時にも同じ版の構成を使ってください。

Release は回帰・性能試験と配布・実導入試験の両方が終わり、`Combine validation results` で結果がそろってから公開されます。試験の不合格だけでは公開を止めず、`Report test failures` ジョブが失敗を報告します。導入前に集計結果と、通常の試験結果を保存する `test-results`、実導入試験の結果を保存する `installation-test-results` を確認してください。

Debian を有効にした場合、`Report Debian test failures` が試験の不合格を公開処理とは別に報告します。試験が不合格でも、結果がそろい配布物の検証と保存が成功していれば公開できます。手動検証では試験が不合格の場合も検証用の配布物を保存してから失敗を報告します。lintian の指摘はジョブのサマリーとログで確認してください。

ビルド、配布物の生成・整合性確認・保存に失敗した場合や、実行をキャンセルした場合は公開されません。必要なジョブや試験の結果が欠けた場合も、合否を確認できないため公開されません。

公開要求の応答が途切れた場合、CI は元の Release ID で公開状態を照会し、タグ・対象コミットとその版で必要な配布物すべてを照合します。公開済みならそのまま完了し、同じ下書きのままなら公開だけを 1 回再試行します。結果を確認できないときは公開成功とみなさず、`develop` への自動取り込みも行いません。

転送が中断した場合は、同じコミットの配布物で公開ジョブを再実行してください。下書きにあるファイルのうち、名前・サイズ・SHA-256 が一致する転送済みのファイルは再送しません。転送に失敗して空のまま残ったファイル（`starter`）は削除して送り直します。転送済みの内容が異なる場合は上書きせずに停止するため、下書きとジョブで使用した配布物を確認してください。

`develop` への自動取り込みも公開成功を条件とし、テストの成否とは分けて実行されます。公開したコミットだけが対象で、その後 `main` に加わった変更は含まれません。既に取り込み済みの場合は変更せずに完了します。

競合した場合は、CI が公開対象のコミットから `feature/sync-vx.y.z[-接尾辞]-to-develop` を作成し、`develop` への取り込み PR を開きます。Summary から PR を開き、取り込み用ブランチで競合を解消して **Create a merge commit** でマージしてください。再実行時は同じ版の PR を再利用し、手動で加えた修正を上書きしません。マージせず閉じた PR は自動で作り直さないため、取り込みを再開する場合はその PR を開き直してください。

PR の自動作成には、リポジトリの **Settings → Actions → General → Workflow permissions** で **Allow GitHub Actions to create and approve pull requests** を有効にしてください。組織ポリシーで禁止されている場合は、組織管理者による許可も必要です。ワークフローは競合解消用の PR を承認・マージしません。権限不足など、競合以外の原因で取り込みに失敗した場合はジョブのログを確認してください。公開済みの Release は維持されます。

Release 本文には、GitHubが生成する変更内容・該当する場合の初参加者・変更履歴へのリンクに続けて、`Build Results` と公開に使用したCI実行へのリンクを掲載します。テストの成否や個別のスキップは、リンク先のCI結果で確認してください。

### 公開せずにCIを手動実行する

[Validate Clutch-CS](../../.github/workflows/validate.yml) を手動実行すると、タグや GitHub Release を作成せずに検証できます。既定では、リリース時と同じビルド・試験・インストーラー検証を実行します。
GitHub の Actions で `Validate Clutch-CS` を開き、`Run workflow` から検証するブランチを選択して実行してください。GitHub CLI でも起動できます。

~~~powershell
gh workflow run validate.yml --ref feature/my-change
~~~

対象には、ワークフロー定義を含むブランチを指定してください。
既定の全件実行では、別々の Windows ランナーで回帰・性能試験と配布物の生成・実導入試験を並行して進めます。試験が失敗しても残りの工程を実行し、最後に検証全体を失敗と判定します。

最初に失敗した工程で止めるには、`stop_on_failure` を有効にしてください。選択した回帰・性能試験がすべて通過してから配布ジョブを開始します。たとえば単体試験が失敗した場合は、その試験コマンドが終了してから結果を保存し、Client 試験以降の工程と配布ジョブは実行しません。Release の公開時には適用されません。

~~~powershell
gh workflow run validate.yml --ref feature/my-change -f stop_on_failure=true
~~~

修正後は、影響を受ける試験と、前回実行しなかった後続の工程を選んでください。
一部の工程を省く場合は、`Run workflow` で該当するスキップ項目を選択してください。CLI では `-f <項目名>=true` を指定できます。

| 項目 | 省略する工程 |
| --- | --- |
| `skip_scripts` | リリース規則・バージョン管理・配布・画面スクリプトの試験 |
| `skip_unit` | 単体試験（性能試験を除く） |
| `skip_client` | Client試験（性能試験を除く） |
| `skip_installer` | Installerの通常試験 |
| `skip_integration` | 結合試験（性能試験を除く） |
| `skip_performance` | 全プロジェクトの性能試験 |
| `skip_package` | 配布物の生成、実インストール・更新・修復・削除の検証、生成物の保存 |

たとえば、通常の結合試験だけを実行する場合は、次のように指定してください。

~~~powershell
gh workflow run validate.yml --ref feature/my-change -f skip_scripts=true -f skip_unit=true -f skip_client=true -f skip_installer=true -f skip_performance=true -f skip_package=true
~~~

特定のクラスやメソッドに絞る場合は、次の項目に `dotnet test --filter` と同じ形式で条件を指定してください。対象工程のスキップ項目は `false` にしてください。

| 項目 | 絞り込む試験 |
| --- | --- |
| `unit_filter` | 通常の単体試験（性能試験を除く） |
| `integration_filter` | 通常の結合試験（性能試験を除く） |
| `performance_filter` | 全プロジェクトの性能試験 |

たとえば、`-f 'unit_filter=FullyQualifiedName~FileTransactionTests'` を追加すると、単体試験の対象を指定したクラスに絞れます。結合試験では `-f 'integration_filter=FullyQualifiedName~ScheduledUpdateProcessTests|FullyQualifiedName~InstallerTcpUpdateTests'`、性能試験では `-f 'performance_filter=FullyQualifiedName~WorkflowPerformanceTests'` のように指定できます。

空欄の場合は、その分類の試験をすべて実行します。単体・結合試験は条件に一致する試験が0件の場合に失敗します。性能試験は、全プロジェクトを通じて一致する試験が0件の場合に失敗します。

ビルドとアナライザーは省略できません。スキップ・絞り込み指定は手動実行にのみ適用され、リリース時は全工程・全試験が実行されます。工程を省略した場合やフィルターを指定した場合は、選択した回帰・性能試験の終了後に配布ジョブを実行します。`skip_package=true` では配布ジョブを起動しません。
選択した工程は実行結果の Summary で確認できます。通常の試験・診断結果は `test-results`、実インストール試験の結果は `installation-test-results`、配布物を生成した場合は `validation-windows` から取得できます。
スキップした工程は、その実行で合格したことにはなりません。検証結果を確認するときは、先に通過した実行の Summary と照合してください。

### Windows ランナーを変更する

リポジトリの Actions 変数で、次の2つのジョブに使用するランナーを指定できます。どちらかが未設定の場合や、同じラベルを指定した場合は全件実行でも直列になります。未設定のジョブには `windows-latest` を使用します。

| ジョブ | 工程 | Actions 変数 |
| --- | --- | --- |
| `Regression and performance tests (4 vCPU)` | ビルド・静的解析・スクリプト試験・単体試験・Client試験・Installer通常試験・結合試験・性能試験 | `TEST_WINDOWS_RUNNER` |
| `Package and installation tests (8 vCPU)` | 配布物生成・実インストール試験・オフライン導入とクラスター参加の検証・配布物の保存 | `RELEASE_WINDOWS_RUNNER` |

両ジョブは同じコミットから別々の VM でビルドします。並行実行時も、同じ VM 内で実通信試験と性能試験を重ねることはありません。直列の場合は `Package and installation tests after regression (8 vCPU)` が同じ配布手順を実行します。並行・直列のうち使わない方の配布ジョブは `skipped` と表示されます。

ランナーごとの Summary で、実際の CPU 数、アーキテクチャ、ゲスト OS の AVX2 対応、ディスク空き容量、実行権限、Windows セッションを確認できます。配布前にスキップされた実導入試験は、配布後の `Installation coverage` と TRX で実施状況を確認してください。通常版と配布版 Native AOT の SignalCapture 試験は実行物が異なります。

並行実行の効果は、両ジョブの開始・終了時刻とキュー待ちから確認してください。所要時間が短くなっても、各ランナーの稼働時間が同じなら課金時間は減りません。回帰試験側のビルドに失敗した場合も、先に始まった配布ジョブの実行分は課金対象になります。

変更する場合は、組織の Actions 設定で `Windows Server 2025 with VS2026` イメージの Windows x64 ランナーを作成し、このリポジトリに利用を許可してください。そのラベルを対象の Actions 変数に設定すると、次回から使用されます。ランナーに `global.json` に対応する .NET SDK がない場合は、ワークフローがインストールします。

## OS ごとの確認範囲

Windows は必須対応環境です。Linux・macOS は Best-Effort とし、配布に必要なネイティブビルド環境と、OS 固有機能の動作をそれぞれ確認してください。
Linux・macOS 向けの配布物は、対象と同じ OS・CPU アーキテクチャの環境で作成してください。Windows から各アプリを発行できても、配布用の Skia や Native AOT 版 SignalCapture は生成できません。

| 対象 RID | 配布時の確認事項 |
| --- | --- |
| `linux-x64`、`linux-arm64` | CoreService に `libporta_pty.so`、Installer に `libSkiaSharp.so` が含まれること |
| `linux-arm`（32 ビット） | SignalCapture と Terminal 用の `libporta_pty.so` は同梱されません |
| `osx-arm64` | CoreService に `libporta_pty.dylib`、Installer に `libSkiaSharp.dylib` が含まれること |

配布先で実行権限と依存ライブラリを確認し、隔離した環境で起動・停止・更新・切り戻しを検証してください。

## 第三者ライブラリの表記を更新する

依存パッケージを更新したら、まず配布先のランタイムを含めて復元し、ライセンスの原文を揃えてください。次は Windows x64 の例です。

~~~powershell
dotnet restore Clutch-CS.slnx
dotnet restore src/ReArtWord.Contents.BackgroundService.ClientHost -p:RuntimeIdentifier=win-x64 -p:SelfContained=true -p:RuntimeFrameworkVersion=11.0.1
./installer/Update-OssNotices.ps1
~~~

別の配布先やランタイムを使う場合は、ClientHost の復元時に指定する値と、`Update-OssNotices.ps1` の `-RuntimeIdentifier`、`-RuntimeVersion` を配布ビルドに揃えてください。

復元したパッケージには、発行時に省かれるものや、同梱するランタイムに含まれるものもあります。`New-InstallPackage.ps1` で配布物を作成し、今回生成された `.work/third-party/<ID>.json` のバージョンと本文を確認してください。インストーラーと Clutch-CS 本体の一覧は別々に記録されます。

確認したファイルを `src/ReArtWord.Contents.BackgroundService.Installer/ThirdParty/catalog.json` に反映し、次のコマンドで Web クライアントの一覧を本体の同梱分に絞ってください。

~~~powershell
./installer/Update-OssNotices.ps1 -PublishedCatalog ./src/ReArtWord.Contents.BackgroundService.Installer/ThirdParty/catalog.json
~~~

両方の一覧と参照先の原文を一緒にコミットしてください。配布物に含まれる `files/THIRD-PARTY-NOTICES.txt` では、インストーラーと本体の両方の表記を確認できます。

ライセンスの選択と補足通知は [packages.json](../../installer/ThirdParty/packages.json) で管理します。ネイティブライブラリを更新した場合は、パッケージの依存一覧だけでなく、配布先ごとのビルド設定とリンク対象も確認してください。取得しただけのソースと実際に組み込んだコードを区別し、追加の通知は [sources.json](../../installer/ThirdParty/sources.json) に出典と SHA-256 を登録してください。

- Skia は [固定したソース](../../eng/native-skia/build.json) と [ビルド設定](../../eng/native-skia/Build-NativeSkia.ps1) に基づき、共通の画像処理ライブラリに加えて、Windows 版では Direct3D・Vulkan 関連、Linux 版では FreeType の表記を同梱します。
- HarfBuzzSharp と ANGLE の依存関係は Skia とは別に確認してください。上流の通知には、複数の OS や任意の機能だけで使用されるライブラリも記載されています。通知に名前があるだけでは、特定の配布物への同梱を意味しません。
