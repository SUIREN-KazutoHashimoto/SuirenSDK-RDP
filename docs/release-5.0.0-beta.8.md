# SuirenSDK.RDP 5.0.0-beta.8

Windows 向け .NET 10 SDK の試験版です。正式版は 4.0.1 です。

### Classic のウィンドウサイズ変更

- 画面が休止してから次の Demand Active を受け取るまでの Fast-Path 描画を、新しい画面へ持ち越さないようにしました。仮想チャネルの通知と Demand Active 後の先行描画は保持します。
- 1 回のビットマップ更新に含められる矩形数の上限を 512 から 4,096 に変更しました。復号する画素数は引き続き更新全体で 4,194,304 までです。座標、長さ、断片の順序も検査します。
- 画面の縮小直後に発生した `InvalidMessage` の調査用に、例外と障害レポートから失敗した検査を識別できるようにしました。公開 API と TLS・NLA の既定値は維持しています。

### 確認した範囲

1920×1080 → 1912×936 → 1172×664 の合成セッションで、旧画面の更新、586 矩形の一括更新、777 矩形の分割更新を個別に比較しました。β.7 の公開 DLL ではすべて 2 回目の再開後、最初の画像を復号する前に `Receive=FastPath Type=1` で停止しました。β.8 では画素と後続イベントを確認しました。実機の原因と解消は未確認です。画像受信後の別の通信断（`TransportLost`）の解消も未確認です。

### 試し方

```powershell
dotnet add package SuirenSDK.RDP --version 5.0.0-beta.8 --source https://api.nuget.org/v3/index.json
```

アプリで読み込んだ `typeof(RdpClient).Assembly` の `AssemblyInformationalVersionAttribute.InformationalVersion` の先頭、または検証 CLI の `--version` で版を確認できます。Classic と自動画面サイズでウィンドウを拡大・縮小し、描画と入力が続くか確認してください。

再発時は `RdpException.FailureReport` または `RdpSession.FailureReport` の `sdkVersion`、`receive`、`messageType`、`check`、`reactivationCount`、`firstBitmapDecoded` を確認してください。例として `BitmapBounds` は表示範囲、`BitmapPlanar` は 32 bpp 圧縮画像、`FastPathFragment` は断片処理を指します。詳細ログの有効化は不要です。接続先、資格情報、画像、通信内容は共有しないでください。
