# SuirenSDK.RDP 5.0.0-beta.6

Windows 向け .NET 10 の RDP クライアント SDK です。動的仮想チャネルの初期化時に、最初の画像が届く前に `InvalidMessage` で切断されるケースを修正しました。

[MS-RDPEDYC 付録 A の注 2・4・6](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedyc/dded273c-59a0-48e6-ac8e-8f7a9c164901) によると、Windows はバージョン 1～3 の機能交換要求で、未使用の Sp ビットを初期化しない場合があります。この要求に限り、Sp の全 4 通りを受け付けます。コマンド、cbId、長さ、バージョン、受信順序の検査は維持します。TLS 証明書検証、NLA、接続の既定値、公開 API に変更はありません。

### 検証範囲

公開版 β.5 に合成したバージョン 3 の要求を渡すと、Sp が 1～3 の場合に `FirstSessionData` で `Receive=VirtualChannel Check=Dynamic` の切断を再現しました。修正後はバージョン 3 種類、Sp 4 通り、信頼性付き UDP 設定のオン・オフの全 24 ケースで Classic の初回描画と 1920×1080 から 1172×664 へのサイズ変更後の描画を確認しました。実際の UDP 接続は使用していません。実機の報告には Sp の値がないため、同一原因かどうかと実機での解消は未確認です。

### 導入

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0-beta.6]" --source https://api.nuget.org/v3/index.json
```

アプリを再ビルドし、読み込んだ版を `typeof(RdpClient).Assembly` の `AssemblyInformationalVersionAttribute` で確認してください。切断時は障害レポートの `lastStage`、`channel`、`messageType`、`check`、`firstBitmapDecoded` を確認してください。動的仮想チャネルの初期化エラーは `DvcCapsHeader`、`DvcCapsLength`、`DvcCapsVersion`、`DvcCapsDuplicate`、`DvcCapsMissing` で区別できます。認証情報や通信内容は共有しないでください。GUI は含みません。安定版は 4.0.1 です。
