# SuirenSDK.RDP 5.0.0 実装仕様

対象は Windows 上の .NET 10 クライアントです。NuGet ID と名前空間は `SuirenSDK.RDP`。公開 SDK は `lib/net10.0/SuirenSDK.RDP.dll` 一つです。GUI、検証 CLI、リモートデスクトップサーバーを含みません。Linux 上の合成試験は Windows 認証の動作保証にはなりません。

## 接続とセッション

- 直接 TCP の既定ポートは 3389。X.224 で NLA を選択し、TLS、CredSSP と Windows SSPI、MCS/GCC、ライセンス確認、能力交換の順に進みます。RD Gateway は WSS を明示指定し、直接接続へ自動で切り替えません。
- TLS は既定で名前、信頼チェーン、失効を検証します。指紋指定は追加照合です。標準検証だけを行う `ProbeTlsAsync` は CredSSP 前に終了します。例外承認コールバックは既定で未登録です。認証方式を制限する場合は `KerberosOnly` などの条件を確認してください。
- 接続期限の既定は 30 秒、最大 5 分。TCP 再試行は既定 0 回、最大 3 回です。期限を延長しません。Gateway では直接 TCP の再試行、信頼性付き UDP、証明書の例外承認を併用できません。
- `ConnectAsync` の完了はセッション有効化を示します。資格情報の送信、Windows ログオン通知、最初の画像、画面への描画完了は個別に扱います。終了理由は `Completion`、最初の障害は `FailureReport` で確認します。受信を止めるとリモート終了を検知できないことがあります。

## 画面と入力

| 項目 | 契約と上限 |
| --- | --- |
| 初期設定 | Classic、1024×768、16 bpp、キーボード 0x0409。要求は各辺 200～8192、合計 16,588,800 画素まで、16・24・32 bpp。確定値は `session.Info` にあります。 |
| クライアント名 | `ClientName` は空白のみ・NUL を許可せず UTF-16 で 15 コード単位まで。省略時は端末名を使用します。認証情報には使えません。 |
| Classic | 左上原点、上から下への BGRA32 矩形。Interleaved RLE、可逆 RGB Planar、32 bpp 画面での 24 bpp 更新に対応。1 更新あたり 4,096 矩形かつ復号元 4,194,304 画素まで。画面全体の上限とは異なります。 |
| 分割更新 | `EnableMultifragmentUpdates` は既定で無効。有効でサーバーと合意した場合、Fast-Path の組み立ては最大 4 MiB・4,096 断片です。バルク圧縮は対象外です。 |
| 動的解像度 | `EnableDisplayControl` を有効にし、`RdpDisplayControlReady` の後に偶数幅を指定します。送信完了では寸法は確定しません。休止時に入力を止め、再開時に描画先と座標変換を再構築します。 |
| 拡張描画 | RemoteFX、Progressive、AVC 420・444・444 v2 は 32 bpp 要求が必要です。選択されたモードと更新単位のコーデックを区別します。AVC は Windows のデコード機能にも依存します。 |
| 入力 | スキャンコード、確定文字列、マウス座標・ボタン・ホイールを扱います。拡張ボタン、タッチ等は個別の機能合意を確認します。フォーカス喪失時は押下状態を解放してください。 |

## オプションとエラー

クリップボードの各形式、音声、機器、UDP は明示的な要求が必要です。ファイルはアプリが一覧取得後に通常ファイルの範囲を要求します。1 回の要求は 1 バイト～1 MiB です。表示名をそのまま保存先に使わず、完了前のデータを確定しないでください。転送単位の失敗と接続の終了は[移行ガイド](developer-v5.md)の手順で区別します。

[診断仕様](diagnostics-v5.md)の JSON は schemaVersion 1。未知の値と未観測の null を許容してください。リモート側の自由文や生データは含めません。API 全体はリポジトリの `tests/SuirenSDK.RDP.Tests/PublicApi.txt` で照合できます。実機検証の境界は[リリースノート](release-5.0.0.md)を参照してください。

## Microsoft 公開仕様との対応

- [MS-RDPBCGR 3.2.5.5.1](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/e3dddf9e-ddc7-4622-a0d4-cc1d68f1f1ac) に従い、Deactivate All 後は描画と入力を休止します。次の Demand Active より前の Fast-Path 描画は新画面に渡しません。チャネル通知と Demand Active 後の先行描画は順序を保ちます。
- [TS_UPDATE_BITMAP_DATA](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/d681bb11-f3b5-4add-b092-19fe7075f9e3) の矩形数は 16 ビットです。4,096 は SDK がメモリを制限するための上限です。
- [MS-RDPEDYC 付録 A](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedyc/dded273c-59a0-48e6-ac8e-8f7a9c164901) の Windows 製品注記に対応し、機能交換要求の未使用 Sp ビットだけを判定から外します。長さ指定に使う Sp は引き続き検査します。
- [MS-RDPECLIP 付録 A](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/bfa8a3bf-cb24-4489-8650-7c152f84aea4) の Windows 互換処理では、宣言長の外側にある余分な 4 バイトを内容に含めません。宣言長不足や不正なストリーム ID は拒否します。
