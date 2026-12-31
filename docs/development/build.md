# 開発環境とビルド

[ドキュメント一覧](../README.md) · [ソース構成](architecture.md) · [配布物の生成](distribution.md)

以下のコマンドは、PowerShell 7 でリポジトリのルートから実行してください。
ソリューション名は **Clutch-CS.slnx** です。

## 必要なツール

| ツール | 用途 |
| --- | --- |
| .NET 11 SDK（11.0.101 以降）・wasm-tools | C#、Web クライアントのビルド |
| PowerShell 7 | ビルド・配布スクリプト |
| Node.js 24 | JavaScript・CSS の静的解析とテスト |
| Git | ソース管理、共通アナライザーの取得 |
| Python 3 | 一部の結合試験、Skia のビルド |
| C++ ツールチェーン | Windows 配布物の Native AOT と Skia のビルド |

Windows の配布物を生成する場合は、Visual Studio の「C++ によるデスクトップ開発」、Windows SDK、CMake ツールに含まれる Ninja も必要です。
OS 固有機能の検証は、対象 OS で実施してください。

## 通常の開発環境を用意する

~~~powershell
dotnet workload install wasm-tools
npm ci --ignore-scripts
dotnet restore Clutch-CS.slnx
./build.ps1 -Configuration Release
~~~

ビルドでは、共通 SourceCodeQuality Core Analyzer、Blazor 用の Razor Analyzer、Avalonia 用の MVVM Analyzer の **1.4.0** を使用します。
アナライザーは restore 時に[公開リポジトリ](https://github.com/raw-inc/ReArtWord.CSharp.SourceCodeQuality.Analyzers)の `main` から取得され、[accepted-commit.txt](../../eng/analyzers/source-quality-core/accepted-commit.txt) に記録したコミットが使用されます。専用の認証情報は不要です。
取得エラーや診断が出た場合は、アナライザーを有効にしたまま原因を解消してください。

一部の診断では、対応する IDE から修正候補を選べます。通常のビルドではソースコードは変わりません。
修正候補を適用する前に、変更内容を確認してください。一括修正できる規則は、[Core](https://github.com/raw-inc/ReArtWord.CSharp.SourceCodeQuality.Analyzers/blob/v1.4.0/docs/rules/core.md#コード修正)・[MVVM](https://github.com/raw-inc/ReArtWord.CSharp.SourceCodeQuality.Analyzers/blob/v1.4.0/docs/rules/mvvm.md#コード修正) の一覧を参照してください。

メソッド宣言の仮引数を複数行に分けた場合は、閉じ丸括弧の直後に `{` を置きます（`RAW452`）。標準のフォーマッターとは改行位置が異なるため、`dotnet format whitespace` を使う場合は、最後に次のコマンドで書式を確認してください。

~~~powershell
dotnet format analyzers Clutch-CS.slnx --no-restore --diagnostics RAW432 RAW452 RAW467 RAW468 RAW469 --severity error --verify-no-changes
~~~

ビルドには `Version.props` に指定したバージョンを使用します。更新方法は[バージョン管理](versioning.md)を参照してください。

## 変更に対応するテストを実行する

更新試験で使う .NET 11 を標準の場所とは別にインストールした場合は、試験用プロセスを起動する `dotnet` の絶対パスを環境変数 `CONTENTS_TEST_DOTNET` に指定してください。`PATH` 上の `dotnet` を使う場合は、PowerShell で次のように指定できます。

~~~powershell
$env:CONTENTS_TEST_DOTNET = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
~~~

Linux では、`CONTENTS_TEST_DOTNET` にシンボリックリンクを指定できます。更新試験は起動前にリンク先を確定し、更新や旧版への復元でも同じ `dotnet` を使用します。リンク切れの場合は試験用アプリを起動する前に失敗します。

Node.js のパッケージ試験では、次のように Node.js 24 以降の実行ファイルを指定してください。単体試験と結合試験で同じ Node.js と npm を使い、依存関係の固定と別の Peer からの実行を確認できます。

~~~powershell
$env:CONTENTS_TEST_NODE = (Get-Command node -CommandType Application | Select-Object -First 1).Source
dotnet test tests/ReArtWord.Contents.BackgroundService.Unit.Tests -c Release --filter NpmScriptPackageTests
dotnet test tests/ReArtWord.Contents.BackgroundService.Integration.Tests -c Release --filter ScriptPackageProcessTests
~~~

`CONTENTS_TEST_NODE` が未指定の場合、実際の npm を使う単体試験はスキップされ、結合試験は `PATH` 上の Node.js を使います。`script.packages.npmPathRequired` が返された場合は、指定した Node.js に npm が付属しているか確認してください。標準配置以外では、選択した Node.js に対応する `npm-cli.js` の絶対パスを `CONTENTS_TEST_NPM_CLI` に指定してください。`npm.cmd` や `PATH` 上の別の npm は使用しません。

~~~powershell
dotnet test tests/ReArtWord.Contents.BackgroundService.Unit.Tests -c Release --no-build --no-restore --filter 'Category!=Performance'
dotnet test tests/ReArtWord.Contents.BackgroundService.Integration.Tests -c Release --no-build --no-restore --filter 'Category!=Performance'
dotnet test tests/ReArtWord.Contents.BackgroundService.Client.Tests -c Release --no-build --no-restore --filter 'Category!=Performance'
dotnet test tests/ReArtWord.Contents.BackgroundService.Installer.Tests -c Release --no-build --no-restore
~~~

変更した機能と障害時の動作に対応する試験を選択してください。対象を絞る場合は `--filter 'Category!=Performance&FullyQualifiedName~テストクラス名'` のように条件を組み合わせてください。
実通信を使う試験群は、ポートや計算資源を競合させないよう順番に実行してください。

Installerの実配置試験は、[生成した配布物](distribution.md)の `files` フォルダーを指定して実行してください。ローカル／接続先WebClientの更新とユーザー自動起動の試験には、サインイン中のWindowsセッションが必要です。

~~~powershell
$env:CLUTCH_TEST_PACKAGE = (Resolve-Path artifacts/package/files).Path
dotnet test tests/ReArtWord.Contents.BackgroundService.Installer.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~RealInstallationTests|FullyQualifiedName~RealWebClientTests|FullyQualifiedName~RealWebClientUpdateTests'
~~~

CIでも配布物生成後に同じ試験を選択します。Session 0ではユーザー自動起動を伴う試験がスキップされ、未確認の試験名と理由がTRXと「Installation coverage」サマリーに表示されます。

配布物のSignalCaptureを検証する場合は、`CONTENTS_SIGNAL_CAPTURE_EXECUTABLE`で実行ファイルを指定してください。
通常は開発用DLLを対象とするパイプ試験を、Native AOT版でも実行できます。試験にはデモ入力を使用します。CIでは配布物生成後にこの経路も検証します。

~~~powershell
$previousCapture = $env:CONTENTS_SIGNAL_CAPTURE_EXECUTABLE
try {
    $env:CONTENTS_SIGNAL_CAPTURE_EXECUTABLE = (Resolve-Path 'artifacts/package/files/core/tools/signal-capture/SignalCapture.exe').Path
    dotnet test tests/ReArtWord.Contents.BackgroundService.Unit.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~ReArtWord.Contents.BackgroundService.SignalCapture.Protocol.Tests.PipeProcessTests'
} finally {
    $env:CONTENTS_SIGNAL_CAPTURE_EXECUTABLE = $previousCapture
}
~~~

CIの結合・性能試験では、リリースと同じReadyToRun方式で発行したCoreServiceを使用します。Windowsで同じ起動条件を確認する場合は、次を実行してから対象の試験を選択してください。通常のビルド出力へ戻す場合は `CONTENTS_TEST_CORE` を解除してください。

~~~powershell
dotnet publish src/ReArtWord.Contents.BackgroundService.CoreService -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -warnaserror -o artifacts/test-core
$env:CONTENTS_TEST_CORE = (Resolve-Path artifacts/test-core/Clutch-CS.CoreService.exe).Path
~~~

切断・再試行の期限や応答時間を実時間で検証する単体試験は、`TimingSensitive` コレクションに置いてください。このコレクションは他の試験と並列実行されません。通知回数などを確認する場合は、固定時間の待機ではなく対象の処理完了を待ってください。

FFmpeg を使う映像・音声試験では、実行ファイルの絶対パスを設定してください。

~~~powershell
$env:CONTENTS_TEST_FFMPEG = 'C:/tools/ffmpeg/bin/ffmpeg.exe'
$env:CONTENTS_TEST_FFPROBE = 'C:/tools/ffmpeg/bin/ffprobe.exe'
~~~

CIでFFmpeg/ffprobeを取得できなかった場合は、これらを必要とする試験だけがスキップされます。対象と理由はTRXに、取得結果は実行サマリーに表示されます。ツールを必要としない試験は継続されます。

実デスクトップ試験は、画面と音声出力デバイスが利用できる Windows の対話セッションで実行してください。通知アイコンには Windows Shell、画面取得には Desktop Duplication 対応環境、GPU 実測には対応する GPU が必要です。GitHub ホステッドランナーでは、利用できない画面機能の試験が理由付きでスキップされます。

RemoteDesktopの閲覧端末判定・時刻プローブ・正常切断の実プロセス試験も、接続時に音声取得を開始するため、同じ実機条件が必要です。デバイスを使わない閲覧端末判定や時刻プローブの通信処理は、単体試験で検証します。

- CI での検証：[公開せずに CI を手動実行する](distribution.md#公開せずにciを手動実行する)
- JavaScript・CSS：[JavaScript の静的解析](javascript.md)・[CSS の静的解析](css.md)
- 分散処理・負荷・復旧：[性能・復旧試験](performance-tests.md)・[試験の所要時間を比較する](performance-tests.md#試験の所要時間を比較する)
- 実 NIC を使う疎通：[2 NIC の手動試験](../../tests/ReArtWord.Contents.BackgroundService.Integration.Tests/Networking/README.md)

### Python の固定パッケージを検証する

`CONTENTS_TEST_PYTHON` には、`venv` と `ensurepip` を利用できる Python 3.10 以降の実行ファイルを絶対パスで指定してください。Debian では Python 本体とは別に、対象の版に対応する `python3-venv` などが必要な場合があります。

~~~powershell
$env:CONTENTS_TEST_PYTHON = (Get-Command python3 -CommandType Application | Select-Object -First 1).Source
dotnet test tests/ReArtWord.Contents.BackgroundService.Unit.Tests -c Release --filter PipImportsUsePinnedVirtualEnvironmentAsync
~~~

Windows で実行ファイル名が `python.exe` の場合は、上記の `python3` を `python.exe` に置き換えてください。未指定の場合、この試験はスキップされます。指定した場合は、試験用フォルダーに `-I -m venv` で空の仮想環境を作り、その環境の pip で依存関係と導入済みパッケージを確認します。OS 側の環境にはインストールしません。

- `script.packages.venvFailed`：仮想環境を作成できません。指定した Python の venv と ensurepip、試験用フォルダーの書き込み権限を確認してください。
- `script.packages.pipCheckFailed`：仮想環境での `pip check` が失敗しました。
- `script.packages.pipInstallFailed`：固定版のホイールを導入できません。依存パッケージと指定した版を確認してください。

### Windowsの権限別に検証する

権限によって動作が変わる機能は、通常のPowerShellと「管理者として実行」したPowerShellの両方で検証してください。管理者権限と、画面・音声・サインインの有無は別の実行条件です。

クリップボード試験は、利用者のクリップボードを保護するため、専用の領域を作成します。この領域の作成には管理者権限が必要です。端末の権限制御と併せて確認する場合は、それぞれのPowerShellで次を実行してください。

~~~powershell
$env:CONTENTS_TEST_PRIVATE_CLIPBOARD = '1'
dotnet test tests/ReArtWord.Contents.BackgroundService.Unit.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~DesktopClipboardTests|FullyQualifiedName~TerminalIdentityTests' --logger trx
~~~

非昇格時は、管理者端末の起動が拒否されることを確認します。昇格時は、管理者権限での端末起動設定と専用領域でのクリップボードの読み書きを確認します。実行時の権限が試験の条件と合わない場合は、理由付きでスキップされます。CIは単体試験でクリップボード試験を有効にし、ランナーの管理者権限・SYSTEM・セッション番号をログとサマリーに記録します。実行できた条件とスキップ理由はTRXでも確認してください。

管理 CLI の Terminal 結合試験では、試験用の CoreService に利用可能な権限を問い合わせます。アプリの起動や入出力は利用可能な権限を明示して検証します。権限ごとの試験では、利用できる場合は子プロセスの実行ユーザーと権限を照合し、利用できない場合は要求が拒否され、起動回数が増えないことを確認します。すべての権限が利用できず起動試験ができない場合は、成功扱いにしません。

~~~powershell
dotnet test tests/ReArtWord.Contents.BackgroundService.Integration.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~Terminal' --settings eng/testing/ci.runsettings --logger trx
~~~

## ローカルで起動する

CoreService の設定は[スクリプトによる導入](../guides/manual-install.md)を参考に、開発用の PC・ポート・保存先を指定してください。

~~~powershell
dotnet run --project src/ReArtWord.Contents.BackgroundService.CoreService -- --config C:/Clutch-CS/config/contents.toml
~~~

別のターミナルで ClientHost を起動できます。

~~~powershell
dotnet run --project src/ReArtWord.Contents.BackgroundService.ClientHost -- --listen http://127.0.0.1:5081/
~~~

`dotnet run` の開発用画面ではオフラインキャッシュを使用しません。
PWA と画面更新を検証する場合は、発行した資材を使用してください。

## 公開ソース ZIP からビルドする

Release のバイナリと同じ版の `Clutch-CS-Source-vx.y.z.zip` を展開してください。
`SOURCE-INFO.json` に対応する Release 名とコミットが記録されています。

公開ソースも、通常の開発と同じアナライザーを使用してビルドします。
前述のツールを用意し、依存パッケージとアナライザーを取得できるネットワーク環境で、次を実行してください。

~~~powershell
dotnet workload install wasm-tools
npm ci --ignore-scripts
dotnet restore Clutch-CS.slnx
dotnet build Clutch-CS.slnx -c Release --no-restore -warnaserror
~~~

インストーラーの生成、Skia のビルド記録、対応ソースの提供は[配布物を作成する](distribution.md)を参照してください。
