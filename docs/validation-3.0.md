# SuirenSDK.RDP 3.0 の移行と確認

## 利用する配布物

.NET 10、Windows x64 を対象とします。アプリが参照するのは nuget.org の `SuirenSDK.RDP` だけです。パッケージに実行バイナリは 1 つだけ含まれます。SDK に GUI の依存関係はありません。GitHub Releases の Windows ZIP には動作確認用の CLI とテストビューアーが含まれます。

## 2.x からの移行

1. 現在のプロジェクトとロックファイルを保存します。分離したテストプロジェクトで参照先を変更し、既存アプリはそのまま残します。
2. nuget.org の公開版を使う場合、Release のタグから先頭の v を外したバージョンを指定します。プレビューは完全なバージョン指定が必要です。

```powershell
$version = "3.0.0"
dotnet add package SuirenSDK.RDP --version $version --source https://api.nuget.org/v3/index.json
dotnet restore --no-http-cache --packages .\verify-cache --source https://api.nuget.org/v3/index.json
dotnet build -c Release --no-restore
```

3. アプリが他の配信元を必要とする場合はその設定を維持します。GitHub Packages を指定するとパッケージが公開されていても GitHub の読み取り認証が必要です。
4. `ConnectAsync`、`ReadEventAsync`、`ReadEventsAsync`、`PresentAsync` を引き続き使用できます。1 つのセッションには同時に 1 つの受信ループだけを使用します。UI のスレッドで受信タスクの完了を同期的に待たないでください。
5. 2.8.0 に戻す場合は元の参照とロックファイルを復元し、アプリ全体を再ビルドしてください。アプリの再ビルドなしの検査は互換性の確認専用です。

## 配布物の検証

GitHub Releases の同じタグから ZIP と SHA256SUMS.txt を取得し、展開前に ZIP の SHA-256 が一致することを確かめてください。nuget.org の署名後のパッケージと GitHub の nupkg ではファイル全体のハッシュが異なる場合があります。配布工程では署名前の nupkg を照合し、nuget.org から復元後の DLL も照合します。

```powershell
$zip = "SuirenSDK-RDP-v$version-win-x64.zip"
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant()
if ((Get-Content -LiteralPath .\SHA256SUMS.txt) -cnotcontains "$hash  $zip") { throw "ZIP mismatch" }
$destination = Join-Path $env:TEMP ([guid]::NewGuid().ToString())
Expand-Archive -LiteralPath $zip -DestinationPath $destination
$cli = Join-Path $destination "SuirenSDK.RDP.Cli.exe"
& $cli --version
& $cli --self-test
```

`--self-test` は SDK の読み込み、合成画素のコピー、座標変換、セキュリティ交渉リクエストの生成を確認します。通信や認証は行いません。終了コード 0 が正常です。

## 実機の確認手順

接続を許可された検証端末のみを対象にしてください。証明書と一致する完全修飾ドメイン名を使用し、資格情報は CLI で対話入力します。Domain、User、Password は非表示です。秘密情報はコマンドやログに含めないでください。

```powershell
& $cli --host server.example.org --check-tls --debug
& $cli --host server.example.org --strict-tls --client-name SDK-TEST --layout 00000411 --view --debug
```

* `--check-tls` は TLS の検査だけです。NLA の選択、CredSSP の送信、チャネル接続、セッションの有効化だけでログオン成功と判定しません。ログオン先のデスクトップと初回描画を確認してください。通知が必要な場合は `RdpLogonNotification` を別に確認します。
* キーボードでテスト文字列を入力し、マウスでウィンドウを操作します。接続先で新たに開いた PowerShell の `$env:CLIENTNAME` と指定値を照合します。証明書の例外を選択した結果は標準 TLS 検証の成功に含めません。
* 各項目は版、OS、確認範囲、所要時間と終了状態を記録します。認証情報、ユーザー・端末の個人情報、画面内容、キー入力やクリップボードは記録しません。

## 検査範囲

| 項目 | 確認方法と限界 |
| --- | --- |
| 接続と入出力 | 2.0.0-rc.1 で標準 TLS、Kerberos、Windows デスクトップ、キーボードとマウス、ClientName を実機で確認しました。3.0 系での実機検証とは区別します。 |
| 互換性 | Windows 配布工程で 1.8.0 と 2.8.0 のサンプルを各公開版でビルドし、同一のアプリに今回の SDK を読み込ませます。3.0.0 の開発環境でも、nuget.org の 2.0.0 でビルドしたサンプルに 3.0.0 の SDK を読み込ませ、再コンパイルせずに動作することを確認しました。すべての業務アプリの互換性を保証するものではありません。 |
| 合成・ローカル試験 | 標準 TLS での拒否、CredSSP の処理順序、表示、入力、切断処理などを検証します。合成チャネルとローカル試験の結果から実サービスへの接続成功は判断できません。 |
| 短時間の連続試験 | 3.0.0 の開発時に合成セッションを 120 秒間維持し、画面と入出力のカウンターを 14 回照合しました。この間に別の合成セッションを 1,300 回作成・切断し、100 回ごとの検査で解放後に参照が残ったセッションは毎回 0 件でした。72 時間の連続試験は実施していません。 |
| 試験機能 | RDP 8 描画、H.264、UDP、RD Gateway、RDS、RemoteApp、デバイス、Remote Credential Guard は個別に有効化してください。実環境での相互運用は未確認です。 |
| 外部連携 | Remote Credential Guard は信頼できる OS 連携プロバイダーを別途必要とします。SDK はローカルドライブ、プリンター、カメラ、スマートカード、認証器を自動操作しません。 |

## ソースでの再現

```powershell
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false -- --soak-minutes 2
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false -- --benchmark
```

出力の `Synthetic completed` で指定時間と実測時間を確認します。通常のテストは指定時間が 0 秒です。中断、カウンターの不一致、途中の切断、長すぎる観測間隔は成功として扱いません。
