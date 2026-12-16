# SuirenSDK.RDP 2.0 の互換性と受け入れ試験

## GUI プロジェクトを使った検証

既存アプリを複製した独立した作業ツリーで、NuGet の参照だけを変更します。検証中は元のロックファイルと配布済みアプリを保存します。新しい接続機能は一つずつ有効にします。

```powershell
dotnet add package SuirenSDK.RDP --version 2.0.0-rc.1 --source https://api.nuget.org/v3/index.json
dotnet restore --no-http-cache --packages .\packages-verify --source https://api.nuget.org/v3/index.json
dotnet build -c Release --no-restore
```

この復元例は依存パッケージがすべて nuget.org にある場合を想定しています。既存プロジェクトに別の依存元が必要な場合は、そのプロジェクトの設定に合わせてください。安定版への復帰時は元のパッケージ参照とロックファイルを復元します。

- 1.x の受信処理では `ReadEventAsync` と `ReadEventsAsync` が引き続き使えます。`PresentAsync` に移行する場合、既存の受信を止め、UI スレッドでは非同期に待ちます。
- 画像・音声・クリップボードは信頼境界を越えるデータです。意図した接続先と利用者の選択に対してのみ有効化します。自動的にローカル端末のデータを送信しません。
- サーバーからのログオフや操作による切断後は、ユーザーが明示的に操作するまで接続を再開しません。再接続後は新しいセッションのイベント処理が必要です。

## パッケージの互換性

Windows の配布工程では nuget.org の 1.8.0 と当時のサンプルでアプリを作成し、元のアプリを実行した後、別フォルダーで SDK の DLL だけを差し替えます。アプリ側バイナリが変わっていないことを照合してから、もう一度実行します。依存関係の異なるすべての GUI アプリを保証するものではありません。

## 合成試験

```powershell
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false -- --benchmark
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false -- --soak-day
```

通常の試験はソケットの外部接続を必要としません。証明書試験にはループバックを使用します。遅延試験は小さな断片と待ち時間を付けて、読み取りを途中で打ち切り、別セッションの入力と表示を確認します。TCP の混雑、実回線のパケット損失や音声の遅延を実測する試験とは区別します。

`--soak-day` は 24 時間、`--soak-72h` は 72 時間の合成セッション反復です。繰り返し回数と参照の残留、管理ヒープの推移を記録します。これらのオプションを実装しただけでは完走の証明になりません。

## 展開した CLI の検証

2.0.0-rc.1 の公開後に開発ブランチに追加したテストです。GitHub Releases の SHA256SUMS.txt と配布 ZIP を照合し、展開した実行ファイルに対してリポジトリのルートから実行します。次の例では展開先を unpacked としています。

```powershell
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false -- --verify-cli .\unpacked\SuirenSDK.RDP.Cli.exe
```

ローカルのテストサーバーに接続し、名前が一致せず信頼されていない証明書の拒否、終了コードとログを確認します。資格情報は使いません。実機へのログオンは別に確認します。

## 実機での受け入れ

管理者が試験用に許可した相手に、標準の TLS 検証と NLA で接続します。認証情報は対話入力で渡します。接続に失敗したときは、最後の到達段階とローカルの分類だけを記録します。証明書や失効確認に例外を設けた試験は通常の TLS 成功に含めません。

```powershell
.\SuirenSDK.RDP.Cli.exe --host server.example.com --check-tls --debug
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --client-name SDK-TEST --view --layout 00000411 --debug
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --view --bpp 24 --graphics-extensions --fit-window
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --view --resize 1920x1080 --monitors 2
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --check-audio
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --observe-minutes 1440 --debug
```

| 項目 | 確認方法 |
| --- | --- |
| 接続 | TLS、選択された認証方式、サーバーのログオン通知と初回画像をそれぞれ確認する。接続先で ClientName を照合する。 |
| 入力と表示 | JIS と IME、フォーカス切り替え、複合キー、追加ボタンを試す。DPI・サイズ変更後の端点のクリックと表示内容を照合する。 |
| 拡張機能 | テスト用アプリで合成画像、許可したサンプルファイルの転送、取り消し、切断後のデータ破棄を確認する。音声は既知の PCM を利用し、送受信順序と実際の再生を分けて確認する。 |
| セッション独立性 | 一方の読み取りを終了した後に別の接続で描画と入力が継続することを確認する。以前の入力を再送せず再接続できることを確認する。 |
| 継続時間 | 24 時間以上の観測時間と途中のセッション終了、応答、メモリ変化を記録する。表示変化のない状態での無通信だけでは疎通を判断しない。 |

検証記録には、版と配布物のハッシュ、OS、試験時間、確認できた項目、終了理由を残します。資格情報、接続先の個人情報、画面、音声、クリップボードや入力内容を収集しません。実施していない試験は未確認とします。
