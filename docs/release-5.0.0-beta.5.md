# SuirenSDK.RDP 5.0.0-beta.5

Windows 向け .NET 10 の RDP クライアント SDK です。ファイル受信時に `ClipboardLength Type=9` でセッションが終了するケースを修正しました。

[MS-RDPECLIP 付録 A の注 1](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/bfa8a3bf-cb24-4489-8650-7c152f84aea4) に従い、クリップボードメッセージの宣言長の外側に 4 バイトが付く形式を扱えます。分割受信したメッセージを組み立ててから、宣言された範囲だけを処理します。末尾の 4 バイトはファイルやハッシュに含めません。通常の形式ではファイル末尾のデータもすべて保持します。

データの不足、4 バイト以外の余分なデータ、不正なストリーム ID は引き続き拒否します。データ本体の上限、既定の設定、TLS 証明書検証、NLA、公開 API に変更はありません。

### 検証範囲

公開版 β.4 で、1 MiB 超の合成ファイルに対する 64 KiB と 1 MiB 単位の要求で同種の切断を再現しました。修正後は末尾の 4 バイトの有無を問わず、ファイル全体の SHA-256 と次のクリップボード通知の受信を確認しています。報告された実機のログには長さの差分がないため、同じ原因かどうかと実機での解消は未確認です。

### 導入

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0-beta.5]" --source https://api.nuget.org/v3/index.json
```

アプリを再ビルドし、読み込んだ版を `typeof(RdpClient).Assembly` の `AssemblyInformationalVersionAttribute` で確認してください。転送失敗時は各イベントの `FailureCode`、切断時は障害レポートの `channel`、`messageType`、`check` を確認してください。ファイル名や内容、認証情報、パケットは共有しないでください。GUI は含みません。安定版は 4.0.1 です。
