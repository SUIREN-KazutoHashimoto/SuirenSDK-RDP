# SuirenSDK.RDP 5.0.0-beta.7

Windows 向け .NET 10 の RDP クライアント SDK です。動的チャネルと画面配置の互換性を改善し、切断時にサーバーの通知と通信エラーを区別できるようにしました。

### 修正した切断

- 作成できなかった動的チャネルや終了済みのチャネルに届いた、正しい形式の CLOSE を無応答で破棄します。使用中のチャネルや転送経路の検査は維持します。
- ローカルの IME 制御やビープ再生を行わない SDK でも、対応する通知の長さを検査して、次の画面更新を受信します。
- 角の一点だけで接するモニター配置を扱えます。隙間、重なり、画面サイズの不一致は引き続き拒否します。

### 解像度変更後の通信断

接続時に Set Error Info 対応を通知します。サーバーから理由が届いた場合は `serverErrorInfo`、理由が届かずフレームの読み取りに失敗した場合は `check` を確認してください。例えば `FramePrefixReset` はフレーム先頭の読み取り中に接続リセットを検出したことを示します。切断を起こした機器までは判定できません。診断モードがオフでも取得できます。例外の自由文、接続先や通信内容は記録しません。

公開版 β.6 の DLL と合成データで上記の互換性問題を再現しました。修正後は Classic で 1920×1080 から 1172×664 と 1912×936 を交互に 24 回切り替え、描画とポインター入力を確認しました。信頼性付き UDP 設定のオン・オフを試し、実際の UDP 通信は行っていません。報告された実機の通信断は原因と解消の確認が残っています。自動再接続は追加していません。

### 導入

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0-beta.7]" --source https://api.nuget.org/v3/index.json
```

アプリを再ビルドし、`typeof(RdpClient).Assembly` の `AssemblyInformationalVersionAttribute` で読み込んだ版を確認してください。再発時の共有は `error`、`disconnectReason`、`serverErrorInfo`、`receive`、`check`、`reactivationCount`、`sinceReactivationMs`、`firstBitmapDecoded` のみにしてください。GUI は含みません。公開 API、TLS 証明書検証、NLA に変更はありません。安定版は 4.0.1 です。

## Windows 実装差の点検記録

公開版 5.0.0-beta.6 の DLL と合成した通常の通信列を使い、受信後にセッションが続くかを確認しました。試験は `tests/SuirenSDK.RDP.Tests/WindowsInteropTests.cs` に含まれます。

| 項目 | β.6 の観測 | β.7 の判定と参照仕様 |
| --- | --- | --- |
| 作成拒否後の CLOSE、既に閉じた ID への CLOSE | `Unsupported / DynamicChannel` | [MS-RDPEDYC 3.2.5.2](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedyc/2c46cdee-9dc7-4c3f-b196-56b4ce24113b) と [注 12](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedyc/dded273c-59a0-48e6-ac8e-8f7a9c164901) に従い、非アクティブな ID への CLOSE は無応答。ID の再利用と別のチャネルの継続も確認 |
| IME 状態、ビープ通知 | いずれも `Unsupported / SessionData` | [IME](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/43dd3676-db23-4139-ab4a-4f2f3a2c0476) は本文 10 バイト、[ビープ](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/4c1683b2-3a92-4319-8f7e-2318b3546c02) は 8 バイトを検証。ローカルの状態変更や再生は行わない |
| モニター同士の角の接触 | `InvalidMessage` | [MS-RDPEDISP 3.1.5.2](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedisp/32525e02-fc5c-4b82-ae87-88a458444902) に沿い、送受信の両方で許容 |
| 切断理由の取得 | クライアントが対応ビットを通知していなかった | [MS-RDPBCGR 3.3.5.7.1](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/e895ef8f-829a-4166-ad29-7d64d200c136) に沿い `0x0001` を設定。[エラーコード一覧](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/a21a1bd9-2303-49c1-90ec-3932435c248c) の 0 は失敗を示さない |
| フレーム受信中の通信断 | リセット、中断、タイムアウトを区別できなかった | `check` で受信箇所と例外の分類を区別。通常のユーザー切断は引き続き障害扱いしない |

### 点検範囲と残る制約

- 接続と再開については、GCC の対応ビット、MCS チャネル、再同期、モニター配置、Set Error Info、受信処理の例外分類を確認しました。サーバーやネットワークが理由を送らず切断した場合、数値コードを補完しません。
- 描画については Fast-Path、ポインターの末尾パディング、Progressive の宣言された末尾データ、AVC と ClearCodec の既存の検査を確認しました。[MS-RDPEGFX 注 5](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpegfx/eca22a41-62ab-4982-9d7d-cec4b7ad95de) の対象バージョンはこの SDK が提示しません。
- [クリップボードの末尾 4 バイト](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/bfa8a3bf-cb24-4489-8650-7c152f84aea4) と動的チャネルの未初期化 Sp は前版までの対応を維持します。DATA_FIRST の長さを引き続き検査し、未知の ID 宛の DATA や使用中の経路をまたぐデータを拒否します。
- 音声入出力、デバイス、タッチ、RemoteApp、ライセンス、UDP、ゲートウェイ、認証の製品注記も参照しました。古い RDPDR バージョン、非対応の圧縮やコーデック、未実装のチャネルのデータを一律に受理する変更は加えていません。旧 Windows や各オプションの全組み合わせを実機で検証したものではありません。
- 再現できたプロトコル上の拒否と、2 回目のリサイズ後の `TransportLost` は別の観測です。通信断の試験では読み取りエラーを合成してレポートの内容を確認しました。実機で通信断が起きた原因の特定には再発時の情報が必要です。
