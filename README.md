# SuirenSDK.RDP 5.1.0

Windows アプリにリモートデスクトップの接続、描画、入力を組み込むための .NET 10 SDK です。直接 TCP と RD Gateway 経由の接続に対応します。GUI はアプリ側で実装します。Windows x64・ARM64 用の CLI と簡易ビューアーは検証用です。

> **転送の上限と未確認事項**
>
> - ファイル単体は送受信とも最大 **4 GiB − 1 バイト（4,294,967,295 B、約 4.295 GB）** です。巨大ファイル対応を交渉しない 32 ビットの範囲です。送信は既定で単体 64 MiB、合計 16 MiB のため、1 件でも実効上限は 16 MiB です。
> - 平坦な受信一覧の合計は互換性のため既定で 549,755,813,760 B です。宣言だけで全量を確保・取得しません。アプリで利用者の承認を得てから取得し、承認後の取得を自動化する場合は `MaximumReceiveTotalFileBytes` を **`uint.MaxValue` 以下**に設定し、空き容量に合わせてさらに制限してください。
> - テキスト・画像・HTML・RTF の **100 MiB は形式ごと、送受信の方向ごとの本体上限**です。総メモリ使用量はこれを超えます。Linux の Unicode 合成転送では、送受信 2 セッションと試験データを含むプロセスのピーク作業セットが 603,881,472 B でした。
> - 通常操作への影響は合成試験でのみ確認しました。ストリームの範囲要求は処理中の 1 件に加えて最大 8 件まで受け付けます。追加枠の超過、応答しない I/O、回線の混雑などで画面更新や入力が遅れる場合があり、遅延の上限は保証できません。
> - **実機未確認**。Windows の実利用環境での NTFS 保存、Explorer と RDP の双方向転送、ARM64 ネイティブ動作、実回線の切断、実際の容量不足、4 GiB 近いファイルの全量往復は未確認です。Windows CI の合成試験とは区別してください。

## 5.1.0 の変更

アプリで選択・承認した複数のフォルダや空フォルダを階層ごと転送できます。[フォルダ転送の手順](docs/clipboard-folders.md)で、保存先の選択と失敗時の処理を確認してください。

大きなファイルを送るときは、利用者が承認したストリームを `OfferClipboardStreamsAsync` で提供できます。相手が要求した範囲だけを読み、設定により 1 件・合計とも最大 4 GiB − 1 バイトまで扱えます。従来のバッファ送信は引き続き合計最大 64 MiB です。

テキスト・画像・HTML・RTF は各形式の送受信上限を個別に最大 100 MiB まで設定できます。クリップボードは既定で無効で、各上限の既定値も変わりません。[設定例と転送中の注意点](docs/clipboard-limits.md)・[リリースノートと未確認事項](docs/release-5.1.0.md)

## 導入と移行

nuget.org への反映後、対象プロジェクトで実行します。

```powershell
dotnet add package SuirenSDK.RDP --version "[5.1.0]" --source https://api.nuget.org/v3/index.json
```

| 目的 | 読む資料 |
| --- | --- |
| 4.0.1 から更新する、受信ループを実装する | [開発者ガイド](docs/developer-v5.md)・[変更履歴](CHANGELOG.md) |
| 接続条件と画面の上限を調べる | [実装仕様](docs/spec-v5.0.0.md) |
| 接続失敗や予期しない終了を調べる | [障害レポート](docs/diagnostics-v5.md) |
| ファイルやフォルダを転送する | [ストリームと上限設定](docs/clipboard-limits.md)・[フォルダの選択と保存](docs/clipboard-folders.md) |
| 配布物を検証する | [5.1.0 の確認と切り戻し](docs/release-5.1.0.md)・[5.0 の確認手順](docs/validation-5.0.md) |

5.0.0 は障害の構造化、Classic・AVC・ClearCodec の描画、Windows のチャネルとファイル転送の互換性を中心に更新しました。診断履歴とローカル保存は既定で無効です。動的リサイズの合成試験と実機での再試験は区別しています。旧画面混入と 512 矩形超の修正は合成試験で確認し、実機の原因と解消は未確認です。

<details>
<summary>4.0.1 までの変更と過去の検証範囲</summary>

## 4.0.1 の検証範囲

### 4.0.1　Progressive の差分描画と受信診断

RemoteFX Progressive で画質の更新後に差分画像を受け取ると、セッションが切断される場合がある問題を修正しました。描画面ごとに差分の基準を保持し、同一フレームでのタイル共有や、予告された領域数より実際の数が少ない場合に対応します。復号エラー時は `Check=Progressive…` で失敗した処理を確認できます。

4.0.1-preview.1 と SDK の実装、公開 API は同じです。

### 4.0.0　Windows 向け RDP クライアント SDK 4.0

3.0 から、接続プロファイル、複数セッションと復旧、回線品質、GPU への転送、モニター選択、閲覧専用、ペン・タッチ、ファイル転送、PCM 変換、RemoteApp のウィンドウ操作、アプリ専用チャネル、記録とオフライン試験を追加しました。SDK は GUI 非依存で、NuGet は 1 パッケージです。テスト用 CLI は Windows x64・ARM64 向けに分けています。ARM64 はクロスビルドまで、RDS・GPU 実機などは未検証です。[導入と検証の範囲](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v4.0.1/docs/validation-4.0.md) をご確認ください。

### 4.0.0-rc.1　4.0 の移行手順と最終互換性検査

ClearCodec の NSCodec サブコーデックを追加しました。メインの MCS メッセージチャネルでは、接続中の RTT・帯域測定とハートビートを追加トランスポートの要求と分けて処理します。UDP 確立に失敗した場合も TCP でこれらのメッセージを処理できます。実機での再確認は未完了です。

[4.0 の確認手順](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v4.0.1/docs/validation-4.0.md) に導入、ロールバック、オフライン試験、実機確認項目を掲載しました。CLI の ZIP にも同梱します。パッケージを利用する 3.20.0 のアプリを再コンパイルせず候補版の DLL で実行する検査を加えました。

### 4.0.0-beta.2　描画待ちの集約と連続動作の確認

`RdpPaintQueue` は初回やリサイズ直後にも変更範囲を検査します。画面の一時停止中に大量の更新が来ても保留するのは再描画領域 1 件です。連続試験には受信カウンターと縮小画像の検証を追加しました。`--benchmark` は単色の合成画像で復号・コピーを計測します。実機でのフレームレートを表す数値ではありません。

### 4.0.0-beta.1　Windows ARM64 用の検証 CLI と統合確認

検証用 ZIP に `win-arm64` を追加しました。`win-x64` と同じマネージド DLL を使い、CPU に合わせて起動ファイルを分けています。NuGet は引き続き `SuirenSDK.RDP` 1 パッケージです。ARM64 版はクロスビルド、PE のアーキテクチャ検査、共通 DLL のハッシュ比較までです。ARM64 実機の動作は未検証です。

### 3.20.0　アプリ向けの診断とオフライン試験

`RdpDiagnostics` を進捗コールバックに指定し、任意の間隔で `Observe(session.Sample())` を呼ぶと、.NET の Meter・ActivitySource・EventSource に段階名と転送量・描画量の集計値を記録できます。外部サービスへの送信やログ保存は行いません。`RdpMockSession` ではアプリが用意したイベント列を同じ描画コールバックに渡せます。ネットワーク接続や資格情報を使わず、画面の切替・受信待ち・中断を試せます。

### 3.19.0　静止画の切り出しと同意に基づくフレーム記録

`RdpScreenCapture.Copy` で選択領域の BGRA32 コピーや縮小画像を作成できます。`RdpFrameRecorder` は利用者の同意を受けてアプリが指定した空のストリームに、明示的に渡した画像だけを書き込みます。`RdpFramePlayback` は時刻指定・速度変更・破損検出に対応します。無圧縮の独自形式です。入力イベント・音声は含みません。画像には機密情報が映る可能性があります。保存先の暗号化、記録中の表示、保持期間はアプリで管理してください。

### 3.18.0　アプリ専用の動的仮想チャネル

`RdpClientOptions.ApplicationChannels` に `APP.` で始まる名前を最大 8 件登録すると、サーバーからの開設・データ・終了をイベントとして受け取れます。`SendApplicationDataAsync` に開設イベントを渡して同じチャネルに返信します。1 通は 1 バイトから 64 KiB までです。既定は無効です。厳格な TLS を必須とし、閲覧専用・Remote Credential Guard・UDP との併用はできません。アプリがイベントを処理する仕組みで、外部 DLL は読み込みません。

### 3.17.0　RemoteApp のウィンドウ操作

描画の受信では、サーバーと合意した仮想チャネルのチャンク長（既定 1,600 バイト、上限 16,256 バイト）を使います。単独で完結する DATA_FIRST も処理し、長さや境界が不正な場合は Receive=VirtualChannel に検査箇所を付けます。

AVC420 のネゴシエーションで、広告済みの RDPGFX 8.1 をサーバーが異なるキャッシュ設定や AVC 無効で確定した場合も、確定した描画方式を通知します。未提示のバージョンや不明なフラグは拒否し、失敗時は Version と Flags を表示します。

`RemoteWindows` は受信済みの部分更新を統合した一覧です。起動応答が成功した後、一覧から選んだウィンドウへ `ControlRemoteWindowAsync` でアクティブ化・最小化・最大化・復元を、`MoveRemoteWindowAsync` で位置と大きさを要求できます。結果は次のサーバー通知で確認します。閉じたウィンドウや更新前の参照は拒否します。公開済みの別名 1 件が対象で、RDS 実機では未検証です。

### 3.16.0　接続ポリシーと証明書情報

`RdpConnectionPolicy` と `ConnectAuthorizedAsync` で接続先とポート、Kerberos、デバイス転送を資格情報の取得前に検証できます。資格情報はアプリのプロバイダーから接続時だけ受け取ります。`PeerCertificate` で接続後に証明書の有効期間と SHA-256 を参照できます。RD Gateway は `ClientCertificate` でクライアント証明書を選べます。Windows 資格情報ストアの自動読み取り、署名付き .rdp の検証、自動 SSO は含みません。Remote Credential Guard には別途 OS 側のプロバイダーが必要です。

### 3.15.0　プロキシと接続アドレスの選択

`RdpGatewayOptions.Proxy` から HTTP CONNECT、HTTPS、SOCKS5 の各プロキシを指定できます。プロキシの URI 内の資格情報や自動的な直接接続への切り替えは許可しません。`AddressMode` は直接接続時に IPv4 専用・IPv6 専用を選べます。`Gateway.ServerCertificateSha256` は標準 TLS 検証に加えてゲートウェイ側証明書を照合します。接続先の証明書の設定とは独立しています。

### 3.14.0　PCM 音声の遅延・音量・ジッター制御

`RdpAudioPlayout` は受信した 16 ビット PCM を順序通りに保持し、到着間隔の揺れに合わせて再生開始の待ち時間を調整します。`TryTake` の再生結果はアプリの出力先へ渡し、元のブロックを順番に `ConfirmAudioAsync` で確認します。`RdpPcmGain.Apply` は録音と再生の両方に使える音量調整とミュートです。`RdpPcmConverter` は音声向けにモノラルとステレオ、8～48 kHz のサンプルレートを変換します。SDK は OS のデバイスを操作しません。計測はローカルのバッファ遅延で、圧縮コーデック・動画リダイレクトは含みません。

### 3.13.0　外部デバイスの要求管理と LPT

`EnableParallelPort` で COM1 とは独立した LPT1 の仮想ポートを選択できます。読み書きと制御は `RdpDeviceRequest` で通知します。`RdpDeviceDispatcher` は操作ごとのハンドラーをアプリが登録した場合だけ呼び、未登録または拒否の場合は拒否応答を返します。物理 USB デバイスやドライバー、スマートカードを自動操作しません。汎用 USB 転送は含みません。

### 3.12.0　選択したファイルの共有と印刷制限

`RdpReadOnlyDrive.FromStreamsAsync` にアプリで選択したファイルを渡し、ディレクトリを自動探索せずに共有できます。`AllowSnapshotEdits` を指定すると既存ファイルの範囲内だけ、接続単位のメモリコピーへの書き込みを認めます。`RdpDriveEdit` が変更を通知し、元のファイルは書き換えません。印刷はテキスト用の仮想キューで `MaximumPrintJobBytes` を設定できます。Easy Print と OS の物理ドライブ全体の転送は対象外です。

### 3.11.0　複数ファイルとストリーミング受信

`OfferClipboardFilesAsync` は明示した通常ファイルを最大128件、合計16 MiBまでまとめて提示します。`RdpClipboardDownload` は受信イベントを `AppendAsync` でアプリ指定のストリームへ書き込み、進捗と SHA-256 を返します。`RequestNextAsync` で次の範囲を要求し、中止時には `CancelClipboardFileRequestAsync` を呼びます。`ResumeAsync` は既知の SHA-256 と部分保存したストリームを受け取り、保存済みの先頭部分も含めて検証します。受信は各 4 GiB未満です。保存先やローカルのパスは SDK が選びません。フォルダー単位の転送は対象外です。

### 3.10.0　クリップボードの方向と形式の制限

`ClipboardPolicy` の `Send` と `Receive` を別々に設定できます。テキスト・画像・HTML・RTF・ファイルの各形式は、従来の有効化設定と方向別の許可が両方ある場合だけ使えます。`MaximumFileBytes` と `FileExtensions` で送受信を制限できます。ローカルのクリップボードを自動で読み書きしません。

### 3.9.0　マルチタッチ、筆圧、IME と 1080p AVC の余白処理

`EnableTouchInput` を明示して `RdpTouchReady` を受信後に `SendTouchFrameAsync` を使えます。各フレームには継続中の全指を含めます。最大 10 点、RDPEI 2.0 では `SendPenAsync` で 1 本のペンの筆圧・傾き・回転・ボタン・消しゴムを転送できます。`RdpImeComposition` で未確定入力をローカルに保ち、確定結果だけを Unicode で送信できます。試験機能で、実際のタッチデバイスとの相互運用は未確認です。

1920×1080 の映像を 1920×1088 で符号化した場合など、H.264 の最終マクロブロック内の右端・下端の余白を扱います。セッション確立後の `InvalidMessage` に、`Receive=FastPath` や `Receive=Graphics` といった受信箇所と、判別できた場合はコマンドやコーデックの番号が付きます。画面内容は含みません。

### 3.8.0　閲覧専用モードと入力制御

`ViewOnly = true` またはテスト CLI の `--view --view-only` で接続するとキーボードとマウスを送りません。`BlockWindowsKeys` は拡張スキャンコードの左右 Windows キーを遮断します。`RdpPointerTracker` は相対移動と高精度スクロールの端数を蓄積して RDP 座標に変換します。相対移動はクライアント側で絶対座標に変換する方式です。閲覧専用モードではクリップボード、機器転送、マイク、RemoteApp は利用できません。

### 3.7.0　モニター選択と証明書確認の診断

`RdpDisplays.Enumerate()` は Windows のモニター配置、回転、拡大率を取得します。`WatchAsync` は初回と変更時に通知します。`Select` に使用するモニターを主画面から順に渡すと、座標を補正した配置を `RequestMonitorLayoutAsync` に渡せます。`RdpDisplays.CopyMonitor` ではサーバーが確定した配置から画面を切り出せます。自動送信や OS の設定変更は行いません。`RdpViewport` には縦横比を固定しない表示を追加しました。

`EnableReliableUdp` を選んでも最初の TCP 接続で `OnSelfSignedCertificate` を登録できます。追加の UDP 経路では標準の証明書検証と元の証明書の一致が必要です。証明書エラーには `CertificatePrompt` が付きます。`Strict` は例外確認なし、`Ineligible` は確認条件を満たさない場合、`HandlerFailed` はアプリの確認処理の失敗です。確認処理の例外やアカウント名は含めません。 署名、期限、証明書の用途などの確認を省略しません。

### 3.6.0　自動表示設定での接続確立と AVC444 v2 の色復元

画面の自動設定でモニター配置通知の送信元 ID が 0 の場合に `FastPathOutputAdvertised` の直後で `InvalidMessage` になる問題を修正しました。接続確立の途中で止まった場合は、進捗と `Activation`・`Check`・`PduType` で段階を確認できます。サーバーの同期、協調、制御許可、Font Map がそろうまで接続完了にはしません。

試験機能 `RdpGraphicsMode.Avc444V2` は RDPEGFX 10.1 と従来の方式を提示します。テスト CLI は `--gfx-avc444v2` です。Media Foundation が利用可能でサーバーの選択が一致した場合に、補助フレームから色差を復元します。実機映像での互換性と処理速度は未確認です。

### 3.5.0　Direct3D テクスチャへの描画

Windows 用の `RdpGpuSurface` で `RdpDesktopBuffer` の更新領域を BGRA の Direct3D 11 テクスチャへ転送できます。`TryPresent` の同期コールバック中だけ、借用した ID3D11Texture2D とデバイスを使用できます。ハードウェアが使えない場合は WARP を試し、失敗時は false を返して元の CPU バッファを残します。D3D12 アプリ向けには D3D11On12 での作成に対応します。圧縮画像の復号から表示までの完全なゼロコピーは未対応です。

### 3.4.0　通信品質の計測と描画レート制御

`session.ConnectionQuality` は Windows 直結時の TCP 往復時間と、利用可能なら信頼性付き UDP のデータグラム送信数・再送数を返します。取得不能な値は null です。再送割合は損失率の推定値ではありません。`RdpSessionSample.TryMeasureSince` の実効転送量と合わせ、`RdpPaintQueue.TryTakeAtRate` に `RecommendedFramesPerSecond` を渡すと回線状況に応じて描画を間引けます。`ReceiveBytesPerSecond` は TLS 内の主経路で受け取るアプリデータに上限を設定します。追加 UDP 経路との併用はできません。

### 3.3.0　通信復旧と再接続

`RdpSessionManager.RecoverAsync` を通信断またはタイムアウト後に呼ぶと、ネットワーク復帰を待って同じ接続先へ接続します。VPN やスリープ復帰時には `RdpRecoveryPolicy.WaitForNetworkAsync` にアプリの準備完了処理を渡せます。自動再試行は認証前の TCP 確立だけです。`TcpRetryCount` と `TcpRetryDelay` は回数と初回待ち時間を指定します。再接続先で既存のデスクトップに戻れるかはサーバーの設定によります。

### 3.2.0　複数セッションの管理と描画の一時停止

`RdpSessionManager(capacity)` で登録枠を設定できます。`OpenBatchAsync` は指定した接続処理を上限付きで実行し、全件成功後にまとめて登録します。失敗・中断時には今回の接続を閉じます。`RemoveBatchAsync` で選択した接続だけを閉じられます。`Uptime` と `InputIdleTime` はクライアント側の経過時間です。`RdpPaintQueue` で受信を継続したまま描画を止め、再開時に更新領域を取り出せます。

### 3.1.0　接続プロファイル

`RdpProfile.Load` は Windows の .rdp と JSON の接続先、ポート、解像度、色深度を読み込みます。テンプレートは第 2 引数で指定できます。クライアント名とキーボード配列は JSON で保存できます。`ToOptions()` で設定を検証し、接続前に `Host` と `Port` を利用者が確認してください。対象外の .rdp 項目は破棄し、ゲートウェイ必須や署名付きのファイルは直接接続に変換しません。資格情報、転送設定、証明書例外を取り込みません。

[移行と確認手順](docs/validation-4.0.md) に、3.x からの移行、配布物の検査、テスト用 CLI の使い方と未検証の範囲をまとめています。

初版の直接接続に加えて、表示・入力・セッション管理・画面サイズ変更・テキストのクリップボード・認証方式の確認・GUI 向け API を段階的に追加しました。既定は単一画面 16 bpp、Windows Negotiate、オンライン失効確認あり、仮想チャネル無効です。セッションは `await using` で閉じてください。ログオンの判断には画面描画や送信完了だけを使用しません。

| 項目 | 判定方法 |
| --- | --- |
| SDK の公開 API | `tests/SuirenSDK.RDP.Tests/PublicApi.txt` に型・メンバー・引数名・既定値を固定し、通常テストで差分を検出します。 |
| 配布物 | Windows CI で CLI の展開、合成画像の描画、パッケージだけを参照するコンシューマーを検証します。GitHub Packages と nuget.org から復元した SDK をリリース版と照合します。 |
| 実機で確認した範囲 | 2.0.0-rc.1 で FQDN を使った厳格な TLS 検証と Kerberos による接続、画面、入力、クライアント名の反映を確認しました。結果の詳細は下記の検証欄を参照してください。 |
| 4.0.1 で実機未検証の項目 | 基本接続とログオン、ARM64、ペンとタッチ、証明書の追加照合、Kerberos 限定モード、Remote Credential Guard、仮想デバイスの転送、RDS、RemoteApp、RD Gateway、プロキシ、MFA、UDP 転送、RDP 8 と H.264 の描画チャネル、複数画面と DPI 変更、クリップボード、音声、再接続、長時間利用、専用 GUI への組み込み。 |

</details>

## 機能別の利用方法

| 機能 | SDK の使い方 |
| --- | --- |
| セッションの計測 | `var before = session.Sample();` で開始時点を記録します。時間を空けて `session.Sample().TryMeasureSince(before, out var rates)` が成功した場合に限り、送受信バイト数、描画矩形数、復号画素数の毎秒の値と区間の復号処理時間を取得できます。別の接続や逆順の計測は無効です。 |
| 接続の保護 | `ServerCertificateSha256` は標準 TLS 検証に加えてリーフ証明書の SHA-256 を照合します。`KerberosOnly` は SSPI の最初から Kerberos に限定します。どちらも証明書の例外確認とは併用できません。 |
| Remote Credential Guard（試験機能） | `ConnectWithRemoteGuardAsync` に信頼済みの `IRdpRemoteGuardProvider` と指紋を設定したオプションを渡します。アプリ側で Windows の認証機能との連携が必要です。SDK 単体でのシングルサインオンには対応していません。 |
| 機器の転送（試験機能） | `RdpClientOptions.Devices` は既定で無効です。既定で読み取り専用の `RdpReadOnlyDrive` と印刷データの受信、シリアル・パラレル・スマートカード・仮想カメラ・WebAuthn の要求を選べます。機器の操作はアプリ側で実装します。`await session.RespondToDeviceAsync(request)` は拒否です。 |
| RDS（試験機能） | `CollectionName` は初回のコレクション名、`RemoteAppAlias` は公開済みの別名です。`RdpBrokerReferralException` は未確認の転送先を示します。自動で接続し直しません。ウィンドウ情報は `RdpRemoteWindow`、起動結果は `RdpRemoteAppResult` で通知します。 |
| RDS CAL（試験機能） | 端末単位のライセンス交換は `Licensing` で明示的に有効化します。独立に照合したライセンス用証明書の SHA-256、実際の端末に固有の安定した 16 バイトの識別子、保護された `IRdpLicenseStore` が必要です。新規ライセンスの要求は既定で無効です。 |
| RD Gateway（試験機能） | `Gateway = new RdpGatewayOptions("gateway.example.org") { UseWindowsAuthentication = true }` で、現在の Windows アカウントによる Negotiate を使います。アプリで認証する場合は代わりに `AcquirePaaCookieAsync` を設定します。プロキシは `Proxy` で指定できます。ゲートウェイと接続先の双方で標準 TLS 検証が必要です。 |
| 動的仮想チャネルの UDP 経路（試験機能） | `EnableReliableUdp = true` で RDP-UDP v1 の信頼性付き経路を許可します。既定は無効です。追加の TLS 検証は例外を許可しません。`ReliableUdpReady` はトンネル確立、`FirstReliableUdpData` は最初のデータ受信を示します。 |
| RDP 8 描画（試験機能） | `BitsPerPixel = 32` と `GraphicsMode = RdpGraphicsMode.RemoteFx` または `RdpGraphicsMode.Progressive` を指定します。既定は `Classic` です。サーバーがチャネルを開いた場合は `RdpGraphicsPipelineReady` で合意を通知し、フレーム終端で更新領域を `RdpBitmap` として渡します。サーバーが開かなかった場合も従来の更新を引き続き受信できます。固定サイズ専用で、NSCodec と描画チャネル単独のリサイズには未対応です。 |
| H.264 描画（試験機能） | Windows で `BitsPerPixel = 32` と `GraphicsMode = RdpGraphicsMode.Avc420`、`RdpGraphicsMode.Avc444` または `RdpGraphicsMode.Avc444V2` を指定します。`RdpGraphicsPipelineReady.Mode` が選択された方式です。Media Foundation を利用できなければ RDP 8 のみを提示します。途中のデバイス障害からの復旧には未対応です。 |
| GUI での表示 | `PresentAsync` は受信したイベントと更新領域を指定の UI コンテキストへ順番に渡します。コールバックを待つ間は次の受信に進みません。接続を閉じると待ち行列に残る描画は取り消され、実行中の処理が終わってからバッファが解放されます。イベントごとに必要な領域だけを `CopyRegionTo` でアプリのバッファへコピーできます。`RdpViewport` は縦横比を維持して表示するアプリのポインター座標変換に使えます。 |
| 複数接続 | `RdpSessionManager` は複数の接続を別々の ID で管理します。`Add(session)` で所有権を渡し、`Snapshot()` で各接続の状態と統計を取得します。`RemoveAsync(id)` は該当する接続だけを閉じます。マネージャーを `await using` で破棄すると残りの接続も閉じます。イベントはセッションごとに独立して読み取ります。 |
| 音声 | `EnableAudioOutput` と `EnableAudioInput` は独立した設定で、既定は両方とも無効です。16 ビット符号付きリトルエンディアンの PCM、8〜48 kHz、モノラル／ステレオに対応します。SDK はマイクやスピーカーを操作しません。デバイスの選択、同意の取得、再生・録音は利用アプリで行ってください。 |
| モニター | `EnableDisplayControl = true` で接続し、`RdpDisplayControlReady` の上限を確認してから `RequestMonitorLayoutAsync` に最大 16 面を渡します。主画面の左上が (0, 0) で、左や上に置く画面には負の座標を指定できます。画面は辺で接し、互いに重ならない配置にしてください。サーバーによる有効化時の寸法と `RdpSessionInfo.Monitors`、その後に届く `RdpMonitorLayoutChanged` が確認材料です。通知がない場合に要求内容を確定値として扱わないでください。画像とポインターの原点は全画面を囲む矩形の左上です。 |
| クリップボード | クリップボードはすべて既定で無効です。`EnableClipboardImages` は CF_DIB、`EnableClipboardRichText` は HTML Format と Rich Text Format、`EnableClipboardFiles` は通常ファイルとフォルダ内のファイルの範囲転送を有効にします。テキストには従来の `EnableClipboardText` を指定してください。形式ごとの受信はアプリが要求した場合に限ります。SDK は OS のクリップボードやファイルを開きません。 |
| 日本語入力とマウス | `RdpJapaneseKeys` に変換・無変換・かな・円記号などのスキャンコードを用意しました。`SendKeyChordAsync` は 1〜16 キーをまとめて送り、すでに押されていたキーを維持します。フォーカスを失ったら `ReleasePressedKeysAsync` で解放できます。`SendCommittedTextAsync` は最大 4096 UTF-16 コード単位の確定文字列を検証してからサロゲートペアを維持して分割送信します。送信途中のキャンセルでは一部が届いている場合があります。`SupportsExtendedMouse` が有効なときは X1/X2 を送れます。`SendScrollAsync` は Windows の符号付き 16 ビットのホイール量を扱います。 |
| 画像の展開 | `EnableMultifragmentUpdates` はサーバーが対応する場合に 4 MiB までの fast-path 分割更新を受信します。`EnableDrawingOrders` は 24/32 bpp で Order 能力を交換した場合に OpaqueRect、MemBlt、Rev.1 の一時キャッシュを有効にします。どちらも既定は無効です。有効時も描画結果は `RdpBitmap` で届きます。`session.GraphicsStatistics` は累積の矩形数・画素数・画像や描画命令の本体バイト数・デコード時間です。ネットワーク待ちや GUI 描画時間は含みません。 |
| 切断と再接続 | `RdpSession.Completion` は、受信処理や切断操作が検知した最初の終了理由とサーバー通知の数値コードを返します。リモートの終了を検知するにはイベント受信を続けてください。終了処理の完了は `DisposeAsync` で待ちます。`RdpClientOptions.TcpRetryCount` の既定は 0 です。1〜3 を指定すると一時的な TCP 接続失敗を 初回の間隔から倍増する待ち時間（既定で 250・500・1000 ミリ秒）で再試行します。接続期限は延長しません。接続確立後の再接続はアプリが判断し、閉じたセッションの `ReconnectAsync` に改めて資格情報と設定を渡します。 |

## 4.0 への移行

[4.0 の導入・動作確認](docs/validation-4.0.md) に 3.x の参照を更新する手順と実機確認の項目を掲載しています。

### 3.0 への移行

2.8.0 からの移行、配布物の確認、バージョンの戻し方は [3.0 の検証手順](docs/validation-3.0.md) を参照してください。パッケージ名は `SuirenSDK.RDP` のままです。既存の受信ループを引き続き使用できます。GUI の実装は SDK の利用側に置きます。

### 1.x から 2.0 への移行資料

[互換性と実機試験の手順](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v2.0.0/docs/validation-2.0.md) に、利用中の 1.x アプリを再利用した検証方法と、実機で確認する項目をまとめました。

## GUI との統合

別リポジトリの GUI では [UI スレッドでの描画例](src/SuirenSDK.RDP/README.md) を参照してください。入力座標の変換には描画と同じ表示領域を使います。

## RDP 8 の描画を試す

Windows の検証 CLI で、下のどちらかを実行してください。接続先は検証を許可された端末の FQDN に置き換えます。2 つのオプションは同時に指定できません。

```powershell
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --view --gfx --debug
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --view --gfx-progressive --debug
```

`GraphicsPipelineReady` はサーバーが RDP 8 の能力を選択したことを示します。画面の初回表示、更新中のスクロールと文字の読みやすさを確認してください。既存の描画方式に戻すにはウィンドウを閉じ、上記の描画オプションを外して手動で再接続します。

* `RemoteFx` は THINCLIENT を、`Progressive` は SMALL_CACHE を要求します。サーバーの選択で THINCLIENT または SMALL_CACHE が有効なら画像キャッシュは最大 4,096 枠・16 MiB、それ以外は最大 25,600 枠・100 MiB です。描画面は合計 33,177,600 画素、圧縮メッセージと展開結果はそれぞれ 16 MiB、Progressive は 4,096 タイルまでです。大きな画面ではメモリ使用量が数百 MiB になる場合があります。
* ZGFX、非圧縮、可逆の平面形式、ClearCodec の一部、Alpha、RemoteFX、Progressive の更新を処理します。確認応答はフレーム内容を SDK の出力用にコピーした時点で返します。GUI の描画完了や OS のログオン成功は別に確認してください。
* チャネルが開かれなければ従来の更新を受けられます。交渉後に未対応形式が届いた場合、古い画面を使い続けないようセッションを閉じます。
* [MS-RDPEGFX](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpegfx/) と [MS-RDPRFX](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdprfx/) を参照しました。開発時の照合では MS-RDPRFX 第 4.2.4 節の 64 × 64 タイルで RGB 各成分の絶対誤差は最大 1 でした。実機の動画性能や画質を保証する値ではありません。

## H.264 の描画を試す

```powershell
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --view --gfx-avc420 --debug
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --view --gfx-avc444 --debug
```

* 描画オプションは同時に 1 つだけ指定します。AVC444 v1 を選ぶと AVC420 と RDP 8 も提示します。`Avc420Negotiated` と `Avc444Negotiated` はサーバーの選択結果です。個々のフレームの圧縮形式や GPU 使用を示すものではありません。
* Windows の Media Foundation と H.264 デコーダーが必要です。Direct3D 11 の初期化時か最初の画像の復号時に失敗した場合はソフトウェアで試します。転送中に復号に失敗した場合は接続を終了します。自動再認証はしません。
* 16 画素単位に切り上げた映像サイズが各辺 4,096 以下かつ 9,437,184 画素以下、同時に映像を処理する面は最大 4 つです。各面と同じ大きさのプログレッシブ 8 ビット 4:2:0 映像を前提に、AVC444 v1 の色補正と指定領域の切り出しを行います。非対応のプロファイル、量子化行列の指定、クロップを含むストリームは拒否します。

## 信頼性付き UDP を試す

```powershell
.\SuirenSDK.RDP.Cli.exe --host server.example.com --strict-tls --view --gfx --reliable-udp --debug
```

* TCP で接続した IP アドレスとポートだけが対象です。サーバーが初期接続中に要求したときに限り、追加の UDP 経路を開きます。TLS の名前、チェーン、失効を標準検証し、TCP 側と同一の証明書であることも確認してからトンネル要求を送ります。UDP 側では資格情報の再送や証明書警告の承認は行いません。
* `ReliableUdpConnecting` は試行開始、`ReliableUdpReady` はトンネル確立、`FirstReliableUdpData` は最初のデータ受信です。サーバーが UDP を使わない場合や追加経路の確立に失敗した場合、TCP 経路を引き続き使用します。既に使っている UDP 経路が切れた場合はセッションを閉じます。
* RDP-UDP v1 の信頼性付きモードで動的仮想チャネルを扱います。送信は 1 パケットずつ応答を待ち、欠損時は再送します。パリティによる復元、非信頼モード、Soft-Sync、静的チャネルの移動、経路の途中切替には未対応です。転送速度や遅延の改善を保証する機能ではありません。
* 参照仕様は [MS-RDPEUDP](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeudp/)、[MS-RDPEMT](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpemt/)、[MS-RDPEDYC](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedyc/) です。

## RD Gateway を使う

WebSocket に対応した RD Gateway でのみ使用できます。次の例は現在の Windows アカウントで指定のゲートウェイに認証します。信頼できるゲートウェイの FQDN を使用してください。CLI で入力する資格情報は接続先の Windows ログオン用です。

```powershell
.\SuirenSDK.RDP.Cli.exe --host server.example.org --gateway-windows gateway.example.org --strict-tls --view --debug
```

* `GatewayTunnelCreated` はトンネルの作成、`GatewayChannelReady` は要求したリソースへの経路の確立です。次に接続先への TLS と NLA を実行します。ゲートウェイが拒否した場合に直結を試みません。直接接続用の UDP、TCP 再試行、証明書の警告を承認するコールバックとは併用できません。
* SDK では `RdpGatewayOptions.Proxy` にユーザー情報を含まない HTTP または HTTPS プロキシのオリジンを指定できます。未指定の場合はプロキシを使いません。ゲートウェイの HTTP リダイレクトには従いません。
* PAA 対応のゲートウェイでは、アプリが必要な本人確認や多要素認証を行い、`AcquirePaaCookieAsync` で発行元のバイナリ Cookie を返せます。呼び出しごとに新しいバイト配列を渡し、キャンセルに対応してください。SDK は送信後にその配列を消去します。認証方式は 1 つだけ指定します。手動認証が必要なら `ConnectTimeout` を最長 5 分まで設定できます。
* [MS-TSGU](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-tsgu/) の WebSocket 経由の方式が対象です。2 本の HTTP 接続、RPC over HTTP、再認証、同意文面の表示、アイドル時間の強制、検疫には対応しません。未対応のポリシーが必要な場合や要求した転送が禁止されている場合は接続を終了します。

## 証明書の追加照合と Windows 認証

証明書の固定値は接続先の DER 形式のリーフ証明書全体から計算します。更新時は事前に別経路で新しい値を確認してください。名前の不一致、期限切れ、信頼できない発行元、失効確認の失敗は指紋が一致しても拒否します。証明書の固定と Kerberos 限定モードはそれぞれ独立した設定です。

`RdpClient.ConnectWithRemoteGuardAsync` は信頼済みの OS 連携部品を提供できるアプリ向けの接続口です。Windows の FQDN、標準 TLS と指紋、相互認証付き Kerberos が必要です。プロバイダーはサービス名と検証済み証明書に対して新しい OS のセキュリティコンテキストを作成します。OS の委任ポリシー、TLS 公開鍵へのバインド、相互認証、保護された委任モードを検証してから `IsRemoteGuardVerified` を返す責任があります。これらを検証できない実装は使用しないでください。

* SDK は MS-RDPBCGR のサーバー対応フラグ、MS-CSSP の順序、MS-RDPEAR の外部ヘッダーを検査します。保護されたペイロードの検証と処理はプロバイダーが担当します。認証コンテキストは接続ごとに破棄します。
* プロバイダーは毎回新しい配列を返し、受け取ったバッファーを保持しないでください。処理中はキャンセルを尊重し、同じセッションの送信 API を呼び出さないでください。失敗時の動作は切断です。認証データを記録しないでください。
* 直接接続の固定サイズの Classic 表示に限定しています。ゲートウェイ、RDS 拡張、機器の転送、UDP、別の動的チャネルとは併用できません。再接続時はこの API からやり直してください。通常の `ReconnectAsync` でパスワード認証に切り替えることはできません。
* Windows 連携部品は同梱していません。テスト用プロバイダーは順序と異常時の停止の検証専用です。実ログオンやシングルサインオンの成功を示すものではありません。

## 仮想デバイスの選択

SDK 専用の試験機能です。アプリは接続先と転送対象を利用者に示し、承認を受けた対象だけを有効にしてください。TLS の例外処理とは併用できません。ゲートウェイの機器転送制限に抵触する場合は中断します。

```csharp
var options = new RdpClientOptions
{
    Devices = new RdpDeviceOptions
    {
        Drive = new RdpReadOnlyDrive(new Dictionary<string, byte[]>
        {
            ["sample.txt"] = "sample"u8.ToArray()
        })
    }
};
```

* `SHARE` は直下の最大 128 ファイル、合計 16 MiB までをコピーして公開します。パスは受け取らず、削除や書き込みはできません。サーバーからの受理結果は `RdpDeviceStatus` で確認します。
* `ReceivePrintJobs` は Generic / Text Only のキューを 1 つ追加し、閉じられたジョブを `RdpPrintJob` で渡します。上限は 4 MiB です。データは未検証で、自動印刷やコマンドとしての実行は避けてください。
* `EnableSerialPort` は COM1 の読み書きと制御、`EnableSmartCardRequests` はスマートカードの制御要求を `RdpDeviceRequest` で通知します。アプリが制御コードを許可リストで検証し、必要な構造を解析して応答します。実機ドライバーへの直接転送は行わないでください。
* `EnableWebAuthnRequests` は WebAuthN_Channel 上の CBOR バイト列を渡します。SDK は CBOR の内容やオリジンを検証しません。アプリが RP、オリジン、要求内容、本人の同意を検証できない場合は拒否してください。秘密鍵や PIN を返す用途ではありません。
* `EnableVirtualCamera` は 640×480、30 fps の単一ストリームを提示します。アプリは `CameraSample` 要求ごとに H.264 のサンプルを最大 1 MiB まで指定します。映像の取得、圧縮はアプリが担当します。WebAuthn とカメラは TCP 接続専用です。
* 要求は受信したセッションで一度だけ処理します。拒否は `await session.RespondToDeviceAsync(request)`、許可は `await session.RespondToDeviceAsync(request, true, bytes)` で応答します。上限は `MaximumResponseBytes` です。要求、応答、印刷データはログに残さないでください。
* 参照仕様は MS-RDPEFS、MS-RDPEPC、MS-RDPESP、MS-RDPESC、MS-RDPECAM、MS-RDPEWA です。

## RDS と RemoteApp

```powershell
.\SuirenSDK.RDP.Cli.exe --host broker.example.org --strict-tls --view --collection Collection01 --remote-app editor --debug
```

* コレクション名は TLS 開始前にルーティング情報として送られます。機密情報を指定しないでください。ブローカーの通知を受けた場合は元の接続を終了します。`RdpBrokerReferralException.TargetFqdn` は未確認の値です。アプリ側で許可リストと照合し、利用者が接続を認めた場合だけ `CollectionName` を外し、`BrokerSessionId` を指定して新しく認証してください。サーバーが送った資格情報、アドレス、証明書を流用しません。
* 公開済みの RemoteApp の別名を 1 つ指定します。先頭の縦棒 2 本、実行ファイルのパス、引数は指定しません。固定サイズの Classic 描画を使います。起動応答は OS ログオンの確認とは別です。GUI は `RdpRemoteWindow` の通知を表示に利用できます。タイトルは未検証の文字列で、ログへの記録は避けてください。ローカルウィンドウへの統合、拡張 RAIL、アイコン表示は未対応です。
* 端末ライセンスの交換は SDK 専用です。アプリは正規にライセンスされた端末に紐づく保護ストアを提供します。`Read` は該当する CAL のコピーを返し、`Write` は戻る前に内容を保護して保存します。パス、ログ、端末名の変更で識別子が変わらないようにしてください。別端末のライセンスは使用しないでください。
* `RdpLicenseOptions.RequestNewLicense` は既定で無効です。発行を許可された環境でのみ有効にしてください。標準 TLS 検証に加え、ライセンス交換用 X.509 証明書の固定 SHA-256 と期限、RSA 2048～4096 ビットが必要です。ライセンス用証明書を省略する方式は対象外です。新規要求時のユーザー名と端末名は ASCII のみ、CAL は 12,000 バイト以下です。規格上の旧式の暗号処理は TLS 内部のライセンス交換に限定しています。
* 参照仕様は [MS-RDPBCGR](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/)、[MS-RDPERP](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdperp/)、[MS-RDPELE](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpele/) です。

## 継続試験と観測

ソースから短い合成試験を行う例です。実在する接続先や資格情報は使用しません。

```powershell
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false -- --soak-minutes 2
```

表示・キーボード・ポインターのカウンターを同じセッションで追跡し、別の接続の作成と破棄を 100 件ずつ繰り返します。観測間隔が 45 秒を超えた場合や処理中に試験を中断した場合は完走になりません。`Synthetic completed` の行に指定秒数、経過ミリ秒、反復回数、継続セッションの検査回数、GC 後の最大管理ヒープ量、最大観測間隔を記録します。試験を行うマシンと実際の接続先の負荷は異なります。

テスト用 CLI の `--observe-minutes N --debug` は追加の入力を送信しません。1 分ごとの受信量と復号画素数の毎秒値、区間中の復号時間を確認できます。受信パケットが増えなかった場合、時間が経過しても接続先の稼働を証明できません。

## SDK の構成

`SuirenSDK.RDP` だけを参照します。NuGet パッケージに含む実行バイナリは `lib/net10.0/SuirenSDK.RDP.dll` だけです。テスト用ビューアーは SDK に含めません。既存アプリではモジュールごとの DLL 参照や名前空間の変更は不要です。

* `src/SuirenSDK.RDP.Transport` はセキュリティ交渉、TLS、CredSSP のフレーム、RDP-UDP などを担当します。
* `src/SuirenSDK.RDP.Codecs` は描画データの展開、色変換、動画の復号などを担当します。
* `src/SuirenSDK.RDP.Common` は長さの検査を行うパケット読み取りなどの共通処理です。
* 上記のソースは SDK に組み込んで配布します。通常のテストで通信と画像復号は個別にもビルドされ、SDK 本体や互いのモジュール、CLI の型に意図せず依存するとビルド時に検出できます。検証用のプロジェクトをアプリから参照する必要はありません。

## 描画の計測

CLI では `--view --bpp 24 --graphics-extensions --debug` を指定すると描画拡張を要求し、終了時に集計値を出力します。描画命令を有効にした場合は、合成用にデスクトップ 1 面と 3 種類各 128 件のキャッシュを追加で使用します。終了時や再有効化時に破棄します。

テストコマンドに `-- --benchmark` を追加すると 1920 × 1080 の単色 RLE を 60 回展開し、画面バッファへのコピーを含む処理速度を出力します。実際の動画・通信・描画速度を示すものではありません。

### Windows での連続接続試験

許可された試験端末で、展開した CLI から次のように実行します。資格情報は対話入力します。

```powershell
.\SuirenSDK.RDP.Cli.exe --host server.example.com --tcp-retries 1 --observe-minutes 480 --debug
```

`--observe-minutes` は 1〜4320 分です。初回のログオン通知と画像を両方受けた後、入力を送らずに観測し、終了時に経過秒数・追加の矩形数・再有効化回数を出力します。`--debug` を併用すると、毎分、観測秒数・累積受信バイト数・最終受信からの秒数（受信なしは -1）・累積矩形数・管理ヒープの推定バイト数を表示します。ローカルの時計による記録です。途中で切断を検知した場合は失敗、利用者の中断は終了コード 130 です。無通信時の疎通や表示遅延は別途確認が必要です。画面やキー入力を記録しません。Windows 10/11、Server 2019/2022/2025 の実機別の接続、切断後の再接続、8 時間の連続利用は未確認です。CI 上の Windows の試験では外部 RDP サーバーに接続しません。

## 別プロジェクトからの利用

5.0.0 の取得先は nuget.org です。GitHub Packages の認証は不要です。プロジェクト単位で版を固定する場合は次の設定を使います。

```xml
<ItemGroup>
  <PackageReference Include="SuirenSDK.RDP" Version="[5.0.0]" />
</ItemGroup>
```

Windows では `tests/SuirenSDK.RDP.PackageTests/WinForms.cs` が SDK のみを参照する描画試験です。プロジェクトに `-p:GuiSmoke=true` を指定すると、合成画像を `PictureBox` に描画し、2 色の画素位置を確認します。RDP 接続は行いません。

[GUI での受信例](src/SuirenSDK.RDP/README.md) を参照してください。検証用 CLI とビューアーはパッケージに含まれません。

## 対応する経路

X.224 → ホスト名と信頼チェーンを検証する TLS → Windows SSPI を使用する NLA/CredSSP → MCS/GCC → ユーザー・I/O チャネルへの参加 → Client Info → ライセンス確認 → 能力交換とセッション有効化。サーバーの同期・制御許可・Font Map を確認すると `RdpClient.ConnectAsync` がセッションを返します。Windows ログオンの通知は、その後 `ReadEventAsync` が返す `RdpLogonNotification` で識別できます。

共通デスクトップの fast-path／slow-path で受け取った 16／24 bpp（非圧縮／Interleaved RLE）と 32 bpp（非圧縮／可逆 RGB Planar）のビットマップを、左上原点・行優先の BGRA32 矩形で返します。入力はスキャンコードの押下・解放、ポインター移動、左右・中央ボタン、対応サーバーでの X1/X2、縦ホイールと対応サーバーでの横ホイールです。要求する既定値は 1024 × 768、キーボードレイアウトは 00000409 です。各辺 200–8192、全体で 16,588,800 画素まで を指定でき、接続後の寸法は `session.Info` で取得できます。

後述の条件を満たさない RDS ライセンス交換、YCoCg 圧縮、上記以外の描画命令、fast-path 入力、バルク圧縮は対応範囲外です。接続時の能力・画面形式が合わない場合はエラーを返します。

ビューアーは最大 32 × 32 のカラー・カーソルと既定／非表示の切り替えに対応します。SDK で受信するには `ReceivePointerUpdates = true` を指定します。サーバーの座標通知でローカルのマウス位置を移動することはありません。

## 実機検証用 CLI

Windows の対話コンソールで、証明書のホスト名に一致する管理下の接続先を指定します。ドメイン、ユーザー名、パスワードは画面に表示しない対話入力で受け取ります。

```powershell
dotnet run --project tools/SuirenSDK.RDP.Cli -c Release -p:EnableSourceControlManagerQueries=false -- --host rdp.example.test --client-name SDK-ALPHA --layout 00000411
```

| オプション | 確認できること |
| --- | --- |
| 既定 | サーバーのログオン通知と最初のビットマップの両方を受信して終了。入力は送信しません。 |
| `--check-audio` | ログオン通知と最初の画像に加え、PCM の受信と応答を確認して切断。再生・保存はしません。接続先で音声が発生しないと時間切れになります。 |
| `--cert-sha256` | `--strict-tls` と併用し、別の信頼できる経路で照合した接続先のリーフ証明書の SHA-256 を区切りなしの 16 進数 64 桁で指定します。`--check-tls` にも使用できます。 |
| `--kerberos-only` | `--strict-tls` と接続先の DNS 名が必要です。Windows SSPI の最初の認証方式を Kerberos に固定し、相互認証を要求します。 |
| `--strict-tls` | ログオンを伴うモードで、自己署名と失効情報の取得失敗について例外の確認を表示せずに接続を拒否します。 |
| `--check-tls` | 資格情報の入力なしで NLA の選択と TLS の検証まで行い、CredSSP を開始せずに切断。証明書の例外は許可しません。 |
| `--debug` | 全モードで接続段階と経過ミリ秒を標準エラーに出力。 |
| `--mcs-only` | 両チャネルの参加確認まで進んで終了。ログオンの確認は既定モードで行います。 |
| `--view` | ウィンドウを開いてキーボードのロック状態を同期します。最初の画像を描画してから、ウィンドウ内で操作したキーとマウスを送信します。閉じると切断します。 |
| `--client-name NAME` | 接続元として通知する名前。省略時は実行端末のマシン名。 |
| `--view --resize 1280x720 --scale 125` | 対応サーバーへ初回に一度だけサイズと表示スケールを要求します。スケール省略時は 100 % です。 |
| `--bpp 16` / `24` / `32` | 要求する色深度。既定は 16。接続後の Desktop 行でサーバーが選択した値を確認できます。 |
| `--layout HEX` | キーボードレイアウトの 16 進表記。日本語の `00000411` を指定すると JIS キーボードを通知します。ビューアーでは変換・無変換などをスキャンコードで送り、接続先の IME を使います。 |
| `--view --local-ime` | Windows のローカル IME が確定した文字列を Unicode 入力で送ります。既定は無効。サーバー未対応の場合は中止します。 |
| `--view` での Ctrl+Alt+End | 接続先に Ctrl+Alt+Delete を送信します。Alt+F4 はビューアーを閉じます。 |
| `--gfx` / `--gfx-progressive` | 32 bpp で RDP 8 描画を要求します。固定サイズの `--view` でどちらか一方を使えます。 |
| `--gfx-avc420` / `--gfx-avc444` | 固定サイズの `--view` で Windows 標準の H.264 デコーダーを使う描画モードを要求します。 |
| `--collection` / `--remote-app` | コレクション名または公開アプリの別名を指定します。`--strict-tls --view` が必要です。 |
| `--gateway-windows` / `--gateway-port` | ゲートウェイの DNS 名と任意のポート（既定 443）を指定します。現在の Windows アカウントを使います。`--strict-tls` が必要です。 |
| `--reliable-udp` | `--view` で動的仮想チャネルに信頼性付き UDP の使用を許可します。 |
| `--graphics-extensions` | 分割更新と対応する描画命令を要求します。 |
| `--tcp-retries N` | 認証前の TCP 接続に対する追加試行数。0〜3、既定 0。 |
| `--observe-minutes N` | ログオン通知と最初の画像を確認後、1〜4320 分の連続観測を行います。 |
| `--port` | TCP ポート。既定は 3389。 |
| `--failure-report` | 障害時に構造化レポートを表示。履歴なし。 |
| `--diagnostics` | 障害時に直近の処理履歴も表示。`--failure-report` と同時指定不可。 |
| `--version` | 読み込んだ SDK のバージョンを表示します。 |
| `--self-test` | 接続せずに合成画素・座標変換・交渉リクエストの生成を確認します。ログオンや実機での描画成功を示すものではありません。 |
| `--help` | 接続を開始せず使用法を表示。 |

終了コードは 0 が指定モードの完了、1 が処理失敗、2 が引数または起動環境のエラー、3 がログオン通知・初回ビットマップの観測期限切れ、130 がキャンセルです。接続期限と既定モードの観測期限はそれぞれ 30 秒です。`CredentialsDelegated`、`ChannelsJoined`、`SessionActive`、サーバーのログオン通知を個別に表示します。画面・入力・認証トークンをファイルや診断出力へ記録する機能はありません。

### クライアント名の確認

```powershell
.\SuirenSDK.RDP.Cli.exe --host rdp.example.test --client-name SDK-ALPHA --view --debug
```

SDK では接続前に `RdpClientOptions.ClientName` を指定します。RDP の Client Core Data に UTF-16LE で送信します。指定名は終端を除いて UTF-16 で 15 コード単位以内です。空白だけの名前、NUL を含む名前、不正な UTF-16、長すぎる名前は拒否します。`--check-tls` では指定できません。

接続先のセッションで新しく開いた PowerShell の `$env:CLIENTNAME` を指定名と比較できます。Windows のセッション情報を直接照合する場合は [WTSQuerySessionInformationW](https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsquerysessioninformationw) の `WTSClientName` を使います。クライアントの自己申告値なので、端末の認証やアクセス制御には使用しないでください。

## 音声の送受信

[音声イベントの処理方法](src/SuirenSDK.RDP/README.md) を参照してください。確認用の CLI で音声出力を要求するのは `--check-audio` 指定時だけです。CLI は音声入力を要求しません。

## クリップボードとファイル転送

SDK で `EnableClipboardText = true` を指定した接続に限り、Unicode テキストの形式通知、要求、提供を扱います。OS のクリップボードを読み書きする処理は含みません。利用者のコピー・貼り付け操作に合わせてアプリから明示的に呼び出します。[利用方法](src/SuirenSDK.RDP/README.md) を参照してください。CLI では無効です。

| 内容 | 既定値 | 設定後の上限 |
| --- | --- | --- |
| Unicode テキスト | 終端込み 32,770 バイト | 100 MiB。UTF-16LE の終端 2 バイトを含む偶数 |
| 画像（CF_DIB）・HTML・RTF | 各 4 MiB | 各 100 MiB。形式ごとに送受信を別々に指定 |
| ファイル送信 | 単体 64 MiB、合計 16 MiB | バッファは合計 64 MiB、ストリームは単体・合計とも 4,294,967,295 バイト |
| ファイル受信 | 単体 4,294,967,295 バイト | 1 回の範囲要求は最大 1 MiB。フォルダの合計は最大 4,294,967,295 バイト |

ファイルはフォルダを含めて 1 一覧 128 件までです。送信元を貸し出す場合は、ファイルごとに内容が固定された読み取り・シーク可能なストリームを用意し、戻り値の `DisposeAsync()` が完了してから再利用・破棄してください。相手が形式を受理した後、読み取りの終了とは別に `ClearClipboardOfferAsync()` で現在の提供を取り下げます。

大きな返信では通常入力も断片の間に送れます。低速回線やストリームの待ち時間、メモリの確保と回収で操作や画面更新が遅れる場合があります。テキストや画像などは全体をメモリに保持します。受信内容の妥当性はアプリで確認してください。[上限の選び方、取消、失敗時の処理](docs/clipboard-limits.md)

## 複数画面とサイズ変更

```csharp
await session.RequestMonitorLayoutAsync([
    new RdpMonitor(0, 0, 1920, 1080, Primary: true, DesktopScalePercent: 125),
    new RdpMonitor(-1920, 0, 1920, 1080)
]);
```

CLI の `--view --resize 1920x1080 --monitors 2` では主画面の右側に同じサイズの画面を追加します。`--view --fit-window` はウィンドウのサイズと DPI の変更が 300 ミリ秒落ち着いてから単一画面の変更を要求します。サーバー応答を待つ間やサイズ変更を利用できない場合は現在の画像を拡縮し、ポインターを変換します。2 つの指定は併用できません。

SDK で `EnableDisplayControl = true` を指定すると、ディスプレイ制御用の動的チャネルを要求します。`RdpDisplayControlReady` を受け取ってから `await session.RequestDesktopResizeAsync(1280, 720, 125)` のように指定します。第 3 引数は表示スケール（パーセント）です。サーバーから再アクティブ化を受けた時点で実際の画面サイズを確認します。要求の送信だけでは変更は確定しません。

## セッションの中断と再開

サーバーが同一接続内で再アクティブ化を要求した場合、ビューアーは以前の画面と入力状態を消去し、再開後の最初の描画まで入力を停止します。通信が切れた場合は終了します。サーバーが切断コードを通知すると `Server error info` に数値が表示されます。再接続は明示的に実行してください。

## AD と Windows Server の確認

`--debug` の `KerberosSelected`、`NtlmSelected`、`OtherSspiPackage` は Windows SSPI が返した認証方式です。ドメイン名やサーバー名から方式を推定しません。これだけでは Windows ログオンや画面表示を確認できません。

`--require-kerberos-for-delegation` を指定すると、Windows Negotiate に相互認証を要求し、最終的な認証方式が Kerberos で相互認証済みの場合だけサーバーの公開鍵確認と資格情報の委任に進みます。ネゴシエーションそのものに対する NTLM 禁止ポリシーではありません。既定では Windows の Negotiate を使い、TLS の検証条件はどちらのモードでも同じです。

管理下の検証環境では、次の順で確認してください。

1. AD と名前解決・時刻同期が機能し、証明書の DNS 名、TERMSRV の SPN、オンラインの失効確認先へ到達できる Windows クライアントを使います。通常権限で接続できる Windows Server の FQDN を指定します。
2. `--check-tls --debug` で TLS の名前・信頼・失効状態を確認します。警告の例外承認を通常の成功に含めません。
3. `--view --debug --require-kerberos-for-delegation` で方式、公開鍵の確認、ログオン通知、初回描画の順に確認します。キーボード、マウス、クライアント名は接続先でも確認してください。
4. 検証結果には OS バージョン、SDK 版、確認できた段階だけを記録します。アカウント、ホスト名、証明書情報、画面内容は記録しません。

実機では短いホスト名で証明書の名前不一致が発生し、証明書の対象となる FQDN を指定して標準の TLS 検証が通りました。名前不一致の場合は接続先と証明書の DNS 名を照合してください。CLI は端末ライセンスの発行要求を行いません。

## 接続の診断

展開したフォルダーから PowerShell で実行します。接続先には管理下の端末名を指定します。

```powershell
.\SuirenSDK.RDP.Cli.exe --host rdp.example.test --check-tls --debug
.\SuirenSDK.RDP.Cli.exe --host rdp.example.test --view --debug
```

最初のコマンドは接続先が NLA を選択したことと、証明書を含む TLS 検証を確認します。ログオンは行いません。ログを保存する場合は末尾に `2> .\rdp-debug.log` を付けます。既存の同名ファイルは上書きされます。標準エラーには段階名・経過時間・エラー分類を出力します。接続先名、ユーザー名、パスワード、トークン、通信データ、キー操作、画面内容をデバッグログには含めません。

- `NlaSelected` はサーバーが NLA を選択した段階です。認証は TLS の確立後に開始します。
- `RemoteCertificateNameMismatch` は指定した名前と証明書名の不一致です。管理者に確認した証明書の DNS 名と接続先を照合してください。
- `UntrustedRoot` は信頼されていないルート、`PartialChain` は証明書チェーンが途中までしか構築できない状態です。管理者に発行元と中間証明書を確認してください。
- `NotTimeValid` は有効期間外、`Revoked` は失効済みです。複数のエラーが同時に表示されることがあります。
- `CredentialsDelegated` は資格情報の送信完了です。Windows ログオンの確認には `LogonNotification`、画像の受信確認には `FirstBitmap` を参照してください。

### ウィンドウを開いても画面が表示されない場合

Windows の RDP 8.0、8.1、10.0～10.5 サーバーは、画面更新に fast-path を必要とします。SDK は Confirm Active で fast-path 出力と長い資格情報への対応を同時に通知します。[Microsoft の実装注記（24、25、36）](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/cbe1ed0a-d320-4ea5-be5a-f2eb6e032853) を参照してください。キーボードとマウスは slow-path で送ります。

`--view --debug` でウィンドウを開くと、サーバーが Refresh Rect をサポートする場合は全画面の再描画を要求します。5 秒以内に最初のビットマップが届かなければ一度だけ再要求します。再接続や再認証は行いません。最初の画像が描画されるまで、タイトルに「画面の受信待ち」と表示します。

| ログ | 確認できた段階 |
| --- | --- |
| `FastPathOutputAdvertised` | fast-path 形式の画面更新を受信できることをサーバーへ通知。 |
| `KeyboardSynchronized` | 初回のロックキー状態の同期を送信。キーの押下は送りません。 |
| `RefreshRequested` / `RefreshUnsupported` | 再描画を要求したか、非対応のため送信を見送ったか。 |
| `ReadStarted` / `FirstSessionData` | 受信待ちの開始と、セッション有効化後の最初のデータ受信。 |
| `FirstFastPathPdu` | 最初の fast-path データを受信。ポインターや同期情報だけの場合もあります。 |
| `FirstBitmapDelayed` / `RefreshRetried` | 初回画像が 5 秒待っても届かず、対応サーバーに再要求。 |
| `FirstBitmapPdu` / `FirstBitmap` | ビットマップ更新の受信と最初の矩形の復号完了。 |
| `FirstPaint` / `PaintSkipped` | Windows の描画処理が走査線を転送できたかどうか。 |

`FirstPaint` は画面の内容やログオンの成功を判定しません。SDK は `session.Info.SupportsRefreshRect` が真のときに `session.RequestRefreshAsync()` で再描画を要求できます。

## 接続先が自己署名証明書を使う場合

通常接続、`--view`、`--mcs-only` では、自己署名のサーバー証明書を検出すると接続先、証明書上の名前、有効期限と SHA-256 指紋を表示します。接続先名が証明書と一致しない場合は、その警告も併記します。自己署名だけでは接続先の身元を証明できません。偽の接続先に資格情報を渡す危険があるため、管理者や接続先のローカルコンソールなど、別の信頼できる経路で RDP 用証明書の指紋を照合してください。

- 指紋が一致し、接続先を確認できたときだけ **Y** で今回の接続を続けます。承認は保存せず、次回も確認します。信頼ストアには追加しません。
- **N、Enter、Esc** など Y 以外のキーで中止します。接続期限（既定 30 秒）を過ぎた場合も認証は開始しません。
- SDK でこの確認を行う場合は `RdpClientOptions.OnSelfSignedCertificate` に対話処理を登録します。`NameMismatch` を警告に反映し、今回だけ承認する場合は `RdpCertificateDecision.ContinueOnce` を返します。SDK の既定と `--check-tls` は承認なしで拒否します。

対象は、単一の非 CA 証明書で自己署名を検証でき、チェーンエラーが `UntrustedRoot` に限られる場合です。署名には RSA PKCS#1 v1.5（2048 ビット以上）または ECDSA（256 ビット以上）と SHA-256／384／512 の組み合わせをサポートします。CA 発行の証明書の名前不一致、未信頼の CA、期限切れ、失効済み、追加のエラーがある場合にはこの確認を出しません。

## 証明書の失効情報を取得できない場合

CLI はオンラインで失効状態を確認します。接続先の証明書に `OfflineRevocation` と `RevocationStatusUnknown` だけが出た場合は、NLA の認証を始める前に接続先、発行者、有効期限、SHA-256 指紋を表示します。続行すると、失効済みの証明書を使う相手に資格情報を渡すおそれがあります。信頼できる経路で指紋を照合してから判断してください。

- **Y** で今回の接続だけ続行します。再接続時には改めて確認します。
- **N、Enter、Esc** で接続をキャンセルします。確認時間は接続期限に含まれます。
- 失効情報を取得できない場合にホスト名の不一致、信頼エラー、期限切れ、失効済み、発行元の失効確認エラーが重なると拒否します。

SDK は既定で失効情報を取得できない接続を拒否します。対話 UI は `RdpClientOptions.OnRevocationUnavailable` に確認処理を登録し、ユーザーの明示選択に応じて `RdpCertificateDecision.ContinueOnce` または `Cancel` を返します。コールバックは TLS 検証中に同期実行されるため、受け取ったキャンセルトークンの期限内に終了させてください。

## 検証

5.0.0 の試験区分は[確認手順](docs/validation-5.0.md)を参照してください。以下の旧版の実機記録は 5.0.0 の検証結果には含めません。

### 2.0.0-rc.1 の実機試験

管理下の Windows 環境で利用者が検証しました。短いホスト名では名前の不一致で TLS 検証が停止し、FQDN では例外承認なしで成功しました。CLI で厳格な TLS 検証を指定し、Windows SSPI で Kerberos が選択され、サーバー公開鍵の検証が完了しました。ログオン後のデスクトップ表示、キーボードとマウスの操作、接続先で環境変数 CLIENTNAME と指定値の一致を確認しました。WTS API の直接照会と 24 時間の連続接続は未確認です。

2.0.0 正式版ではこの RC と同じ SDK 実装を使用し、CLI の長時間観測用ログと配布物の試験を追加しました。

### 初期ビルドの実機試験

検証用ビルド `d9af93c`（Windows x64、.NET 10）の結果です。実機試験は管理下の Windows から Windows への直接接続で、利用者が対話操作を行いました。

| 試験 | 確認した内容 |
| --- | --- |
| 実機の `--view` | TLS と NLA/CredSSP でログオンし、単一画面を表示。接続先でキーボードとマウスの操作を確認。 |
| 実機の `--client-name` | 指定したクライアント名が接続先で一致したとの報告。 |
| 自動テスト | 合成データ・ループバックの 88 件がクラウドと Windows で通過。Windows では追加の合成画像テストを含む 89 件が通過。 |
| Windows x64 検証用 ZIP | 展開した 9 ファイルのハッシュ、CLI の起動とヘルプ、ループバックでの自己署名警告のキャンセルを確認。 |

実機試験には自己署名証明書への接続をその都度確認して続行したケースを含みます。信頼済み証明書での一連の実機動作、WTS API による直接照会、他の Windows バージョンや RDS 構成での互換性は、この結果の対象外です。

### 継続動作の検証

通常のテストには、合成画面の受信、入力、切断、参照解放を 100 回繰り返す試験と、読み取り途中のキャンセル、書き込み中の切断要求の試験が含まれます。`Synthetic cycles` は合成セッションの試行数です。実機ログオン数ではありません。管理メモリの測定値は傾向を調べるための参考値です。

追加で 8 時間の合成試験を実行する場合は、下記のテストコマンドの末尾に `-- --soak` を付けます。短時間で検証する場合は、代わりに `-- --soak-minutes 1` のように 1〜4320 分を指定できます。実機接続を伴う長時間試験と別リポジトリの GUI 統合試験は未確認です。

### 自動テストの実行

```sh
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false
```

Windows ではテストコマンドの末尾に `-- --viewer-smoke` を付けると、合成データだけを使ったウィンドウ試験も実行します。最初の再描画要求に応答せず、再要求で fast-path 形式の RLE 圧縮した試験画像を返し、Windows の初回描画成功後に自動終了します。

合成ストリームとループバックを使い、TLS の拒否、CredSSP の順序、MCS/GCC の割り当て、有効化、ログオン通知、RGB565 と RLE の復号、入力 PDU、切断を検証します。実際の Windows アカウントや外部の RDP サーバーは使用しません。
