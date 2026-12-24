# SuirenSDK.RDP 5.0.0-beta.4

Windows 向け .NET 10 の RDP クライアント SDK です。接続先から手元へクリップボード経由でファイルを貼り付けた際に、ファイル転送の失敗がデスクトップの切断につながる問題に対処しました。

- ファイル一覧は標準の形式に加え、宣言されたデータの末尾が 8 または 16 バイト境界までゼロで埋められた形式を扱えます。これは互換性のための処理です。ファイル名、件数、サイズ、拡張子などの検査は維持します。
- 一覧が利用できない場合は一覧全体を拒否します。要求と対応が取れたデータが空、または要求より長い場合は、無効なデータを渡さずにその要求を失敗として返します。どちらもセッションを継続できます。
- メッセージの長さや応答の識別子が不正な場合などは、引き続きプロトコルエラーになります。クリップボードの処理で停止した箇所は障害レポートの `channel`、`messageType`、`check` で区別できます。

### アプリでの扱い方

従来どおり `RdpClipboardFileList` と `RdpClipboardFileChunk` の `Success` を確認してください。失敗時はその転送を中止して不完全な出力を破棄し、セッションのイベント受信は続けます。失敗したチャンクを `AppendAsync` に渡さないでください。両イベントに読み取り用の `FailureCode` を追加しました。成功時は null です。

- 一覧の失敗には `FileListCount`、`FileListLength`、`FileListPadding`、`FileDescriptor`、`FileName`、`FilePolicy` があります。
- 受信データの失敗は `EmptyRange`、`RangeLength` で区別できます。`RemoteRejected` と `OfferChanged` は両方のイベントで発生します。

描画方式の変更を案内する前に `FailureReport.Receive` を確認してください。`VirtualChannel` かつ `Channel == "Clipboard"` の場合はクリップボード処理を調べます。診断に接続先、ファイル名、内容やパケットは不要です。

### 導入と検証範囲

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0-beta.4]" --source https://api.nuget.org/v3/index.json
```

再ビルド後、実行中の版は `typeof(RdpClient).Assembly` の `AssemblyInformationalVersionAttribute` で確認できます。β.3 の公開 DLL で同じ種類の切断を合成データで再現し、修正後の転送とセッション継続を確認しました。実機での原因の一致と解消は未確認です。TLS、NLA、クリップボードの既定設定に変更はありません。GUI は含みません。安定版は 4.0.1 です。
