# ターミナルを使う

[ドキュメント一覧](../README.md)

Terminal は、ピア上のシェルや対話型アプリを操作する機能です。Web と[管理 CLI](#管理-cli-から操作する) で同じ端末を引き継げます。セッションは CoreService が管理するため、ブラウザーを閉じてもプロセスは動き続けます。

Linux の 32 ビット Arm 版（`linux-arm`）には、シェルの起動に必要な `libporta_pty.so` が含まれていません。

## 接続と終了

1. `Terminal` を開き、左の「Cluster / Peer」で接続先を選んでください。
2. `Shell` で使うシェルを選び、**ユーザー実行** または **管理者実行**を押してください。候補には実行ファイル名と絶対パスを表示し、先頭の候補が既定で選択されます。
3. 既存のセッションを操作する場合は、共有セッション一覧で **引き継ぐ**（Take over） を押してください。操作権が現在の画面へ移り、以前の画面からの入力は受け付けなくなります。
4. 画面との接続だけを切る場合は **接続解除**（Disconnect）を押してください。シェルも終了するには、共有セッション一覧の **終了**（End）を押し、対象を確認して **セッションを終了** を押してください。画面移動やブラウザーの終了だけではシェルは終了しません。

![Gallery の render-a にユーザー権限で接続した例。上にシェルと接続操作、左に Peer と共有セッション、右に端末を表示](../images/terminal.png)

## シェルの選択

CoreService は起動時に PATH と標準のインストール先からシェルを検索します。通常のシェルの追加・削除や PATH の変更を反映するには、CoreService を再起動してください。Store 版 PowerShell のアプリ実行エイリアスは再起動せずに更新できます。

| OS | 検索する場所 | 既定の優先順 |
| --- | --- | --- |
| Windows | PATH と標準のインストール先にある PowerShell、Windows PowerShell、cmd、bash、sh、Nushell、Git Bash | pwsh → Windows PowerShell → cmd |
| Unix 系 | `SHELL`、`/bin/sh`、`/etc/shells`、PATH 上の既知のシェル | 有効な `SHELL` → `/bin/sh` |

一覧は最大 64 件です。候補を調べるためにシェルを起動することはありません。選択したシェルが削除された場合や、権限・依存関係に問題がある場合は、別のシェルに切り替えずに起動を中止します。選択の変更は既存のセッションには影響しません。

### Microsoft Store 版の PowerShell 7 を使う

接続先のユーザーで **PowerShell 7（Store・通常ユーザー専用）** を選び、**ユーザー実行** を押してください。管理者や SYSTEM で起動する場合は、PC 全体にインストールされたシェルを選んでください。

- **PowerShell 7（パッケージ本体）** はバージョン別の実行ファイルです。直接起動すると `hostfxr.dll` の読み込みがアクセス拒否になる場合があります。通常ユーザーでは、パッケージ本体ではなくアプリ実行エイリアスを使用してください。
- 候補が表示されない場合は、接続先の Windows 設定で「アプリ実行エイリアス」を開き、利用するユーザーの PowerShell の `pwsh.exe` が有効か確認してください。Terminal に戻り、**Peer 一覧を更新** を押してください。
- ログオンユーザーの切り替えやストアの更新で選択中のパスがなくなったときは、一覧を更新してシェルを選び直してください。既存の端末には共有セッション一覧から接続できます。

## セッションの共有

「共有セッション」には、選択中の Peer だけでなく、検出したすべての Peer のセッションが表示されます。「Cluster / Peer」と「共有セッション」は別々にスクロールできます。画面幅が狭い場合は「Peer と共有セッション」を開いてください。

「実行中」はシェルが動作していることを示します。この画面から操作できるセッションは一覧の先頭にあり、「接続中」と表示されます。別の ClientHost から操作を引き継ぐには、Host 名、Cluster と Peer、シェル名、セッション ID を確認して「引き継ぐ」を押してください。

ClientHost が一覧の取得をまとめて行い、ブラウザーへ返します。取得は最短 3 秒間隔、最大 4 件の並列実行です。情報を取得できなかった Peer のセッションは「未確認」と表示され、再取得できるまで引き継ぎや終了はできません。

<details>
<summary>共有セッションを終了するときの確認画面</summary>

一覧と確認画面にはセッション ID の先頭 8 文字が表示されます。ID 全体を確認するには、終了確認画面の「セッションID」を開いてください。

![共有セッションの終了確認。Cluster、Host、Peer、セッションの識別子と接続状態を表示](../images/terminal-end.png)

</details>

### 通信と再接続

端末の入出力には、`Browser ↔ WebSocket ↔ ClientHost ↔ TCP ↔ CoreService` の継続接続を使います。ClientHost から CoreService への TCP 通信を許可してください。接続には指定した IP と、有効期間が短い一回限りの接続許可を使います。

端末のプロセスは CoreService が管理します。画面との接続が切れても動作を続け、出力・操作権・終了状態が変わると通知します。短時間の入力をまとめ、受け付けた連番を確認してから次を送ります。端末のリサイズは、実際に行数・列数が変わった場合だけ行います。

出力は最大 64 KiB ずつ送り、ブラウザーでの描画完了を待って次を送信します。CoreService が保持する出力は 256 KiB で、表示が遅れて保持範囲を越えた場合は欠落を表示します。

再接続時は、保存済みの出力を表示し終えるまで入力と端末からの応答を止めます。過去の色問い合わせなどに再び応答してシェルへ入力が混入するのを防ぐためです。新しいセッションや再接続後に届いた問い合わせには通常どおり応答します。

## 実行ユーザーと権限

Windows のユーザー実行は通常の権限で起動します。使用するアカウントは、CoreService の起動方法によって変わります。

| CoreService の起動方法 | ユーザー実行で使うアカウント |
| --- | --- |
| 通常ユーザーで起動 | 同じユーザー |
| 管理者として起動 | 同じユーザーの通常権限 |
| LocalSystem サービス | コンソールにログインしているユーザー |

管理者実行では、同じ対象ユーザーの昇格済みトークンを使います。必要な権限を取得できない場合は作成ボタンを無効にし、API からの要求も拒否します。UAC の確認画面や別アカウントの資格情報を使って昇格する機能はありません。作成前に対象ユーザーが変わった場合も、セッションは作成しません。

CoreService が LocalSystem で動き、コンソールにログイン中のユーザーがいない場合は、ユーザー実行を無効にし、管理者ボタンを `＋ SYSTEM実行` に切り替えます。作成したセッションには `SYSTEM` と表示します。

画面ロック中でもユーザーのトークンを取得できる場合は、そのユーザーを使います。トークンへのアクセス拒否を、未ログインとみなして SYSTEM 実行へ切り替えることはありません。Unix 系では、CoreService の実効権限で起動できるモードだけを使用できます。

### 厳密な非昇格（試験的設定）

`/terminal?experimental=true` を開くか、[試験的な機能を常時有効にする](web-client.md#試験的な機能を有効にする)と、`厳密な非昇格: OFF / ON` を選べます。既定は OFF です。ON では必要に応じて本人のトークンを Windows の LUA 規則で制限し、通常シェルを Medium 整合性で起動します。子プロセスを起動するためのアクセス権も、その起動用トークンに設定します。

設定は選択した CoreService に保存され、次に作成するセッションへ適用されます。CoreService の再起動やブラウザーの変更後も有効で、URL から `experimental=true` を外しても保存値は変わりません。起動済みのセッション、Windows と CoreService 自体のセキュリティ設定は変更しません。

別の画面で設定が変更されていた場合は保存を拒否します。保存結果を確認できない場合は、CoreService から状態を取得し直します。

## 画面とキーボード操作

セッション作成ボタンの隣に接続解除ボタンがあります。右側のアイコンでは、操作欄を含む画面全体と、端末表示だけの全画面を切り替えられます。Esc、接続解除、セッション切替、画面移動で全画面を終了します。全画面を閉じても共有シェルは終了しません。

端末だけの全画面でも右クリックメニューを使用できます。表示領域が変わると、余白を除いた内側の寸法に合わせて端末の行数・列数を更新します。

コピー・貼り付けは、ツールバー、右クリックメニュー、`Ctrl+Shift+C`／`Ctrl+Shift+V` から行えます。ブラウザーがクリップボードへのアクセスを許可しない場合は、理由と利用できるショートカットを表示します。

矢印キー、Tab、Ctrl+C なども使えます。貼り付けは端末の bracketed paste 設定に従い、8 KiB ずつ順に送信します。入力には連番を付けて重複を防ぎ、受け付けたことを確認できない入力は自動で再送しません。

端末の下には補助キーを表示します。小さい画面では横にスクロールできます。

- Ctrl・Alt・Shift は、もう一度押して解除するまで有効です。文字入力、矢印キー、ほかの補助キーと組み合わせられます。
- Esc、Tab、Del、Backspace、Enter、矢印、Home／End、PageUp／PageDown を直接送信できます。
- Shift は英字の大文字化、Tab、移動キーに適用します。記号はソフトウェアキーボードから入力してください。
- 接続先の変更、切断、貼り付け、ウィンドウからの移動時は Ctrl・Alt・Shift の選択を解除します。画面幅の変更では選択を維持します。

補助キーは端末アプリケーションのカーソルキーモードに従います。OS 上で修飾キーを押したままにする操作ではありません。未接続など、入力できない状態ではボタンを無効にします。

## 管理 CLI から操作する

Windows の配布物のルートから PowerShell 7 で実行する例です。あらかじめローカルの ClientHost を起動し、接続先を監視するネットワークを選択してください。CLI は指定した URL の ClientHost にだけ接続します。接続できないときに別の待受を探したり、サーバーを起動したりはしません。

```powershell
$cli = '.\files\cli\ReArtWord.Contents.BackgroundService.CommandLine.exe'
$url = 'http://127.0.0.1:5081/'
$target = @('--url', $url, '--cluster', 'studio', '--peer', 'render-01')

& $cli @target terminal capabilities
& $cli @target terminal shells
```

`capabilities` では通常ユーザーと管理者の実行可否、実行アカウント、疑似端末（PTY）と直接起動の対応状況を確認できます。`shells` はシェル名と絶対パスの一覧です。同じ名前が複数ある場合はパスで指定してください。

Store 版を通常ユーザーで起動する場合は、接続先の `storePowerShell.userPath` を指定してください。手元の PC のパスは使いません。

```powershell
$catalog = & $cli @target terminal shells --json | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$catalog.storePowerShell.userPath) {
    throw '接続先の PowerShell のアプリ実行エイリアスを確認してください。'
}
& $cli @target terminal open --shell $catalog.storePowerShell.userPath
```

### ClientHost の実行ファイルを使う場合

管理 CLI を配置していない PC では、ClientHost の実行ファイルからも同じ Terminal 操作ができます。**最初の引数に `terminal` を指定してください。** 常駐用の `--listen` と `--state` は使わず、起動中の ClientHost の URL を `--url` に指定します。

次の 2 行は、同じピアでシェルを開く方法です。どちらか一方を実行してください。

```powershell
& $cli @target terminal open
.\files\client\Clutch-CS.ClientHost.exe terminal open @target
```

Linux では、ClientHost を配置したディレクトリから次のように実行します。

```sh
./Clutch-CS.ClientHost terminal open --url http://127.0.0.1:5081/ --peer studio/render-01
```

手元では常駐中の ClientHost と同じ OS ユーザーを使い、Windows では昇格状態も合わせてください。同じ ClientHost に接続すれば、一方で開いた端末をもう一方から引き継いだり、元の操作 ID で結果を照会したりできます。

### アプリを直接開いて質問に答える

次の例では、接続先にある設定ツールを一度だけ起動します。「保存しますか？」などの質問にはそのままキーボードで回答してください。ツールが終了すると、最後の出力と終了コードが表示され、手元のプロンプトに戻ります。シェルを先に開く必要はありません。

```powershell
& $cli @target terminal exec -it --cwd 'C:\展示 設定' -- config-tool.exe
& $cli @target terminal exec -it -- python -q
```

Python は `exit()` で終了できます。手元の端末で対話中の Ctrl+C はアプリに送られます。**プロセスを残して離れる**には Ctrl+] を押してください。操作中に通信が切れた場合は、起動し直す前に一覧を確認してください。

```powershell
& $cli @target terminal list
& $cli @target terminal attach --session-id $sessionId
& $cli @target terminal detach --session-id $sessionId
& $cli @target terminal close --session-id $sessionId
```

`$sessionId` には一覧に表示されたセッション ID を指定してください。別の端末で操作中なら、引き継ぐ前に対象を確認します。`detach` は同じローカル利用者が CLI で開いている接続だけを解除します。`close` は対象を確認したうえでプロセスを終了します。確認中に接続先や所有者が変わった場合は再確認が必要です。接続し直すと直前の出力が再生されます。履歴の一部が失われている場合はその旨が表示されます。

シェルを使い続ける場合は `terminal open`、シェルを選ぶ場合は `terminal open --shell <名前または絶対パス>` を使用してください。実行先の既定は通常ユーザーです。管理者実行は `--admin`、SYSTEM 実行は `--system` で指定します。引継ぎと終了でも対象に合わせて権限を指定してください。指定した権限が利用できなくても、別の権限でやり直すことはありません。

### 複数の PC のバージョンを調べる

1. `targets` で ClientHost が検出しているピアを確認します。
2. `preview` で対象、除外したピア、ホストごとの実行回数、実行内容と権限を確認します。この時点では起動しません。

```powershell
& $cli --url $url --cluster studio --all-peers terminal targets
$plan = & $cli --url $url --cluster studio --all-peers --exclude-peer render-02 terminal preview --expect-count 4 --parallel 2 --timeout 30 --json -- config-tool.exe --version | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not $plan.planId) { throw '計画を作成できませんでした。' }
$plan | ConvertTo-Json -Depth 8
```

3. 内容を確認したら、5 分以内に計画 ID を指定して開始してください。以下では受け付けた時点で手元に戻るように `-d` を指定しています。同じホスト上の複数ピアでそれぞれ起動する場合のみ、実行回数を確認して `--allow-same-host` を追加してください。

```powershell
$id = [guid]::NewGuid().ToString('D')
$accepted = & $cli --url $url --cluster studio terminal start --plan-id $plan.planId --operation-id $id -d --json | ConvertFrom-Json
if ($LASTEXITCODE -eq 0) { $id = $accepted.operationId }
```

4. 元の操作 ID で結果を確認します。次の例は、起動できなかったピアや出力が不足したピアも、期待したバージョンとは異なるピアと一緒に表示します。

```powershell
$report = & $cli --url $url --cluster studio terminal status --operation-id $id --json | ConvertFrom-Json
$code = $LASTEXITCODE
if (-not $report.results) { throw "結果を取得できませんでした。CLI 終了コード $code" }
$report.results |
    Where-Object { $_.outcome -ne 'succeeded' -or $_.truncated -or $null -eq $_.stdout -or $_.stdout.Trim() -ne '2.4.0' } |
    Format-Table peerId, hostId, outcome, processExitCode, stdout, reason
```

`--all-peers` は計画作成時に検出できた範囲です。後から参加したピアは追加されません。対象の実体、ホスト、経路、実行ユーザーや権限が変わっていた場合は、開始前なら全体を、開始後なら該当するピアの起動を見送ります。起動済みの処理は取り消しません。コマンドや制約の詳細は[管理 CLI の Terminal 操作](../reference/command-line.md#terminal-操作)を参照してください。

## セッションの上限と終了

| 項目 | 上限 |
| --- | --- |
| ピアごとのセッション数 | 16 |
| セッションごとに保持する出力 | 256 KiB |
| 画面のスクロールバック | 3,000 行 |

シェルは `Terminate` または CoreService の終了まで動作を続けます。CoreService の再起動後にシェルを復元する機能はありません。終了済みの古いセッションは自動で削除します。

## 同梱ライブラリ

対話端末には[Porta.Pty](https://github.com/tomlm/Porta.Pty) 2.2.2と[xterm.js](https://github.com/xtermjs/xterm.js) 6.0.0、addon-fit 0.11.0を使用します。xtermの配信資材とMITライセンスは`Client/wwwroot/vendor/xterm`に同梱し、画面表示時に外部CDNへアクセスしません。

実装とブラウザー試験は[ソース構成](../development/architecture.md#terminal-の実装とブラウザー試験)を参照してください。
