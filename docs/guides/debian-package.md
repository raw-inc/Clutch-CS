# Debian パッケージから導入する

[ドキュメント一覧](../README.md) · [セットアップの使い方](install.md)

Windows が主な対応環境です。Debian 13 amd64 向けの配布物は検証用で、AVX2 を使用できる環境が必要です。Arm と macOS はこのパッケージの対象外です。専用の APT リポジトリはありません。

1. 同じ版の `.deb` と `.deb.sha256` を入手し、同じフォルダーに置いてください。
2. 配布元を確認し、次のようにハッシュの照合とインストールを行ってください。ファイル名は使用する版に合わせてください。

   ```bash
   file=Clutch-CS-v0.6.1-alpha-linux-amd64.deb
   sha256sum -c "$file.sha256" && sudo apt install "./$file"
   ```

3. 一般ユーザーで `clutch-cs --help` を実行してください。デスクトップでセットアップを開く場合は `clutch-cs-setup` を実行してください。ウィンドウが表示される環境が必要です。実行に .NET SDK や共有ランタイムの追加導入は不要です。
4. CoreService や管理画面は配布元とは別の場所に導入してください。手動でサービスを導入する場合は、[サービス導入仕様](../reference/service-installation.md)を参照し、管理者が PowerShell 7 で `/usr/lib/clutch-cs/installer/Install-Offline.ps1` に `-Platform Linux`、設定ファイル、導入先、登録名を指定してください。通信キャプチャには libpcap と適切な権限が必要です。

APT が管理するのは `/usr/lib/clutch-cs` の配布一式と CLI・セットアップの起動用ファイルです。インストールだけではサービス登録やクラスター参加は行われません。新しい版のファイルを同じ手順でインストールしても、別途導入した CoreService と管理画面は更新されません。稼働中の環境は[保守の手順](maintenance.md)に従って個別に更新してください。配布元を Updater の更新先に指定しないでください。

配布一式を削除する場合は `sudo apt remove clutch-cs` または `sudo apt purge clutch-cs` を実行してください。別途導入したサービス、管理画面、設定や履歴は残ります。配布元の実行ファイルを手動の起動設定や更新設定から参照している場合は、削除前に参照先を確認してください。
