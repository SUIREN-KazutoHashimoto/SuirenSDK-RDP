# SuirenSDK.RDP

Windows から Windows へ直接接続する .NET 10 用クライアント SDK です。ライブラリには UI、CLI、資格情報の保存機能は含まれません。TLS の証明書検証と Windows SSPI による NLA を使用します。

## 5.0.0-beta.8 の変更点

Classic の解像度変更で、休止中に届いた古い Fast-Path 描画を再開後の画面に適用する問題と、512 矩形を超える更新での切断を修正しました。上限は 1 更新あたり 4,096 矩形かつ 4,194,304 画素です。障害レポートの `check` でビットマップ検査の失敗を区別できます。合成セッションで確認しており、実機の原因と解消は未確認です。

## 5.0.0-beta.7 の変更点

動的チャネルの終了通知、IME・ビープの通知、角で接するモニター配置による切断を修正しました。切断理由をサーバーから受け取れるようにし、通信断の診断も改善しました。合成試験で連続リサイズを確認しましたが、実機で報告された通信断は原因と解消が未確認です。

## 5.0.0-beta.6 の変更点

動的仮想チャネルの機能交換要求で Windows が未使用ビットを初期化しなかった場合に、最初の画像を受信する前に切断される問題を修正しました。初期化時のエラーは障害レポートの `check` と `messageType` で区別できます。合成セッションで確認しており、実機での解消は未確認です。

## 5.0.0-beta.5 の変更点

一部の Windows がクリップボードメッセージの宣言長の外側に付ける 4 バイトに対応しました。ファイル受信時にこの形式で起きていた ClipboardLength の切断を修正しました。1 MiB を超える合成ファイルで SHA-256 の一致とセッション継続を確認しています。実機での解消は未確認です。

## 5.0.0-beta.4 の変更点

クリップボードからファイルを受信する際、一覧の末尾の所定のゼロ埋めに対応しました。受信できない一覧や、要求と対応する空または過大なデータは転送の失敗として返し、セッションを継続できます。合成データで確認しました。実機での切断解消は未確認です。

`RdpClipboardFileList` と `RdpClipboardFileChunk` の `Success` が false のときは、追加した `FailureCode` を確認してください。その転送は中止し、不完全な出力を破棄してセッションのイベント受信を続けます。メッセージ境界や要求との対応を確認できない場合は引き続きプロトコルエラーとなります。

## 5.0.0-beta.3 の変更点

ClearCodec のグリフを画素数が同じで縦横が異なる領域に再利用できます。帯の高さの上限は 52 画素です。障害レポートの check でグリフの参照先や画素数の不一致を区別できます。

サーバーが選んだ AVC の有効・無効とキャッシュ容量を反映します。ビットマップキャッシュは THINCLIENT または SMALL_CACHE なら最大 16 MiB、それ以外は最大 100 MiB で、必要な分だけ確保します。合成試験で確認しました。実機での切断解消は未確認です。

## 5.0.0-beta.2 の変更点

AVC 444 v2 の選択時に従来の AVC 444 更新も表示できます。ClearCodec では、最初の層が画像の一部を描き、残りの画素を後続の層で埋める形式に対応しました。合成データでの確認です。実機での切断解消は未確認です。

障害レポートの `check` で `AvcNegotiation`、`ClearCodecResidual`、`ClearCodecSequence` などの区別ができます。描画内容やパケットを記録する必要はありません。

## 5.0.0-beta.1 の変更点

接続や受信に失敗したときは `session?.FailureReport ?? RdpFailureReport.FromException(error)` でレポートを取得し、`ToJson()` で確認できます。詳細な履歴は `RdpClientOptions.Diagnostics` に `new RdpDiagnosticOptions { Enabled = true }` を指定した場合に記録します。ローカル保存は別途有効化します。SDK は自動送信しません。

Classic の 32 bpp 画面で 24 bpp 矩形を受け取る処理、圧縮フラグの判定、パレット更新を修正しました。合成試験での確認です。実際の動的解像度変更後の切断との因果関係や Windows での解消は未確認です。

## 4.0.1 の対応範囲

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

[移行と確認手順](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v4.0.1/docs/validation-4.0.md) に、3.x からの移行、配布物の検査、テスト用 CLI の使い方と未検証の範囲をまとめています。

Windows 用 .NET 10 を対象とし、Windows からの直接 TCP 接続、RD Gateway 経由の接続、TLS、NLA、単一画面と接続後のモニター配置変更を扱います。初期の実機試験に続いて合成プロトコル試験、ループバック、Windows の描画テストと別プロジェクトからのパッケージ利用試験を行っています。AD 環境の運用投入や追加機能の実機互換性の確認は残っています。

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
| クリップボード | クリップボードはすべて既定で無効です。`EnableClipboardImages` は CF_DIB、`EnableClipboardRichText` は HTML Format と Rich Text Format、`EnableClipboardFiles` は通常ファイルの範囲転送を有効にします。テキストには従来の `EnableClipboardText` を指定してください。形式ごとの受信はアプリが要求した場合に限ります。SDK は OS のクリップボードやファイルを開きません。 |
| 日本語入力とマウス | `RdpJapaneseKeys` に変換・無変換・かな・円記号などのスキャンコードを用意しました。`SendKeyChordAsync` は 1〜16 キーをまとめて送り、すでに押されていたキーを維持します。フォーカスを失ったら `ReleasePressedKeysAsync` で解放できます。`SendCommittedTextAsync` は最大 4096 UTF-16 コード単位の確定文字列を検証してからサロゲートペアを維持して分割送信します。送信途中のキャンセルでは一部が届いている場合があります。`SupportsExtendedMouse` が有効なときは X1/X2 を送れます。`SendScrollAsync` は Windows の符号付き 16 ビットのホイール量を扱います。 |
| 画像の展開 | `EnableMultifragmentUpdates` はサーバーが対応する場合に 4 MiB までの fast-path 分割更新を受信します。`EnableDrawingOrders` は 24/32 bpp で Order 能力を交換した場合に OpaqueRect、MemBlt、Rev.1 の一時キャッシュを有効にします。どちらも既定は無効です。有効時も描画結果は `RdpBitmap` で届きます。`session.GraphicsStatistics` は累積の矩形数・画素数・画像や描画命令の本体バイト数・デコード時間です。ネットワーク待ちや GUI 描画時間は含みません。 |
| 切断と再接続 | `RdpSession.Completion` は、受信処理や切断操作が検知した最初の終了理由とサーバー通知の数値コードを返します。リモートの終了を検知するにはイベント受信を続けてください。終了処理の完了は `DisposeAsync` で待ちます。`RdpClientOptions.TcpRetryCount` の既定は 0 です。1〜3 を指定すると一時的な TCP 接続失敗を 初回の間隔から倍増する待ち時間（既定で 250・500・1000 ミリ秒）で再試行します。接続期限は延長しません。接続確立後の再接続はアプリが判断し、閉じたセッションの `ReconnectAsync` に改めて資格情報と設定を渡します。 |

## 複数接続を扱う場合

```csharp
await using var manager = new RdpSessionManager();
var id = manager.Add(await RdpClient.ConnectAsync(host, credential, options));
var session = manager.Get(id);
// ここで session.ReadEventsAsync を使い、接続ごとに受信します。
var status = manager.Snapshot().Single(item => item.Id == id);
if (status.Termination?.Reason is RdpDisconnectReason.TransportLost or RdpDisconnectReason.Timeout)
{
    // 再接続の判断と資格情報はアプリから改めて渡します。
    session = await manager.ReconnectAsync(id, freshCredential, options);
}
```

管理 ID はプロセス内の識別子です。再接続後は新しいセッションのイベント受信を開始します。以前のキー入力、クリップボードや音声は再送しません。サーバーからのログオフ、利用者による終了や認証エラーは管理 API の再接続対象にしません。`TrafficStatistics` は MCS のユーザーデータと fast-path 本体の合計で、TCP・TLS のヘッダーは含みません。アイドル画面では長時間データが来ない場合があります。

## UI スレッドで変更領域を描く

ウィンドウを作成した後、UI スレッドの `SynchronizationContext.Current` を取得してください。次の例ではコールバックが BGRA32 の所有コピーを受け取ります。画面部分の処理だけを示しています。入力、音声、ログオン通知、クリップボード等も同じイベントループで処理します。

```csharp
using SuirenSDK.RDP;

static Task RenderAsync(RdpSession session, SynchronizationContext ui,
    Action<RdpRegion, byte[], int> update, CancellationToken token)
{
    return session.PresentAsync((frame, ct) =>
    {
        var region = frame.DirtyRegion;
        if (!region.IsEmpty)
        {
            int stride = region.Width * 4;
            var copy = new byte[stride * region.Height];
            frame.Desktop.CopyRegionTo(region, copy, stride);
            update(region, copy, stride);
        }
        return ValueTask.FromResult(true);
    }, ui, token);
}
```

`frame.Desktop` はコールバックの間だけ有効です。受信を中断してセッションを開いたままにするには false を返します。同じセッションで別の受信ループを開始しないでください。読み取り中にキャンセルすると接続は終了します。UI スレッドから同期的に待たず、常に await します。

画面の表示サイズやリモートの解像度が変わるたびに `new RdpViewport(session.Info, clientWidth, clientHeight)` を作り直し、`Bounds` に画面を描画します。`TryMapPointer(clientX, clientY, out int x, out int y)` が true の場合だけリモートへ入力します。

## イベントを直接読み取る場合

接続先、資格情報、キャンセルトークンはアプリから渡します。表示処理はアプリの UI スレッドに切り替えてください。

```csharp
using System.Net;
using SuirenSDK.RDP;

static async Task DisplayAsync(string host, NetworkCredential credential,
    Func<RdpBitmap, Task> paint, CancellationToken cancellationToken)
{
    var options = new RdpClientOptions { ClientName = "SDK-ALPHA" };
    await using var session = await RdpClient.ConnectAsync(
        host, credential, options, cancellationToken: cancellationToken);

    await foreach (var update in session.ReadEventsAsync(cancellationToken))
    {
        if (update is RdpBitmap bitmap)
            await paint(bitmap);
    }
}
```

### GUI の描画バッファーとイベント

`ReadEventsAsync` は要求に応じて順にイベントを返します。読み取りは接続ごとに 1 か所にまとめてください。ループを break した場合にもセッションは閉じません。終了時には `await using` または `DisconnectAsync()` で解放します。

```csharp
static async Task ReceiveAsync(RdpSession session,
    Func<int, int, byte[], Task> presentOnUiThread, CancellationToken token)
{
    using var desktop = new RdpDesktopBuffer(session.Info);
    await foreach (var update in session.ReadEventsAsync(token))
    {
        if (desktop.Apply(update))
        {
            await presentOnUiThread(desktop.Width, desktop.Height, desktop.Bgra32.ToArray());
        }
    }
}
```

この例は別のスレッドで安全に描画できるよう、更新ごとに全体のコピーを渡します。フレームバッファーを UI スレッドで管理できる場合は、同じスレッドで `Apply` と描画を行い、更新矩形だけを転送するとコピーを減らせます。`Bgra32` は次の更新で内容が変わります。中断時と破棄時にバッファーを消去します。コピーを保管する場合はアプリ側で保護・消去してください。

- `RdpBitmap.Bgra32` は左上原点、行優先の BGRA32 矩形です。描画位置は `X` と `Y`、サイズは `Width` と `Height` です。
- `session.Security` から TLS 版、SSPI の方式、相互認証の有無を取得できます。`RequireKerberosForDelegation = true` は Windows Negotiate の結果が相互認証済みの Kerberos のときだけ CredSSP 委任を許可します。OS の NTLM 制限を代替する設定ではありません。
- ログオン通知は `RdpLogonNotification` で確認します。キーボードとマウスの入力にはセッションの `SendKeyAsync` と `SendPointerAsync` を使用します。
- `KeyboardLayout = 0x0411` で JIS を選択します。リモート IME には `SendKeyAsync` を使います。ローカル IME で確定済みの文字列は `session.Info.SupportsUnicodeInput` を確認し `SendTextAsync` で送れます（1 回 1〜64 UTF-16 コード単位）。同じ操作を二重送信しないでください。未確定の変換状態や候補は転送しません。
- `SendPauseAsync()` は Pause キーの押下と解放をまとめて送ります。`SendWheelAsync(x, y, delta)` の 1 ノッチは 120 で、正数は上方向です。横方向は `SupportsHorizontalWheel` が真のときに `horizontal: true` を指定します（正数は右）。
- `RdpSessionDeactivated` では入力を止めて画面を消し、読み取りを続けます。`RdpSessionReactivated.Info` のサイズで描画領域を作り直します。古い入力の再送は行いません。
- `RdpException.ServerErrorInfo` はサーバー通知がある場合だけ切断コードを返します。`IsClosed` の後に `await session.ReconnectAsync(credential, options)` で同じ接続先へ新しい TLS・NLA 接続を開始できます。資格情報や証明書の承認は引き継ぎません。以前の Windows セッションへの復帰は保証されません。
- 読み取りのキャンセルはセッションを終了します。アプリ側でキャンセルと `RdpException` を処理してください。
- `RdpClientOptions.BitsPerPixel` は 16（既定）／24／32 を指定できます。実際の値は `session.Info.BitsPerPixel` で確認します。
- `ReceivePointerUpdates = true` にすると、`RdpPointerShape`（最大 32 × 32 の BGR24 と AND マスク）、`RdpSystemPointer`、`RdpPointerPosition` が届きます。
- 単一画面で `EnableDisplayControl = true` を指定した場合、`RdpDisplayControlReady` の後に `await session.RequestDesktopResizeAsync(1280, 720, 125)` で画面サイズと表示スケールを要求できます。幅は 200〜8192 の偶数、高さは 200〜8192、全体で 16,588,800 画素まで、デバイス倍率は 100・140・180 %、スケールは 100〜500 % です。サーバーが通知した画素数の上限も適用します。確定した寸法は `RdpSessionReactivated.Info` を参照してください。
- RD Gateway の RPC over HTTP、ローカルの実ドライブや物理デバイスの自動転送は対象外です。

## 音声イベントの処理

- 出力を有効にした場合、`RdpAudioOutputReady.Formats` に交渉した形式が届きます。対応形式がなければ空です。`RdpAudioBlock.Format` に従い `Pcm` を再生または破棄して、到着順に一度だけ `await session.ConfirmAudioAsync(block)` を呼びます。未確認の上限は 64 ブロックです。再生を別スレッドに渡す場合は `RdpAudioOutputClosed` で保留中の処理を止めます。
- 入力を有効にした場合は、最新の `RdpAudioInputReady` イベントを保持します。利用者が送信を許可した音声だけを、その形式と `PacketBytes` に合わせて `await session.SendAudioAsync(ready, pcm)` で送ります。形式が変わったら以前のイベントを使わず、`RdpAudioInputClosed` で停止します。音声の記録や自動再送は行いません。
- 音声は TCP の仮想チャネルを使います。圧縮コーデック、UDP、デバイス制御には対応していません。

## テキストのコピーと貼り付け

`EnableClipboardText` は既定で無効です。有効にするときは、信頼できる接続先に限定してください。SDK は OS のクリップボードに触れません。アプリで次の手順に沿って利用者の操作を処理します。

1. `RdpClipboardReady` を待ちます。`RdpClipboardFormatsChanged.HasUnicodeText` でリモートのテキスト提供状況を追跡します。
2. 利用者が貼り付けを選んだときに `await session.RequestClipboardTextAsync()` を呼び、受信ループで `RdpClipboardText.Text` を受け取ります。要求中に内容が変わった場合や拒否された場合は null です。
3. 送信時は利用者が選んだ文字列だけを `await session.OfferClipboardTextAsync(text)` に渡します。形式の応答は `RdpClipboardOfferResult` です。承認後は、相手が要求すると文字列を送信します。提供を取り下げるには null を渡します。

NUL なしの UTF-16 で 16,384 コード単位までです。送受信中の操作は一つずつ完了を待ちます。テキスト本体やイベントのシリアライズ結果をログに記録しないでください。

## 画像・書式付きテキストとファイル

`RdpClipboardReady` の後で、利用者が選んだデータに限り提供・要求します。応答はイベントの受信ループで処理します。送信と受信を同時に開始せず、前の応答を待ってください。

- `RdpClipboardFormatsChanged` で `HasDib`、`HasHtml`、`HasRichText` を確認します。`RequestClipboardDataAsync(format)` に対する `RdpClipboardData.Success` が真なら `Data` が形式本来のバイト列です。`OfferClipboardDataAsync(format, data)` で提供できます。1 形式最大 4 MiB です。HTML と RTF は長い形式名の交渉が必要です。信頼できない内容を直接描画・実行しないでください。
- `HasFiles` が真なら `RequestClipboardFilesAsync()` で一覧を取得できます。`RdpClipboardFileList.Files` の各要素は表示名とサイズです。単一階層でサイズが既知の 4 GiB 未満の通常ファイルに限り、最大 128 件まで扱います。受信側で保存先を決定し、相手の表示名をパスに使用しないでください。
- 利用者が選択した一覧の要素をそのまま `RequestClipboardFileChunkAsync(file, offset)` に渡します。既定は 64 KiB、最大 1 MiB です。成功した `RdpClipboardFileChunk` の `BytesThrough` を次の開始位置にし、`IsLast` で終了します。空ファイルは一覧のサイズ 0 で完了です。`CancelClipboardFileRequestAsync()` は未着の応答を破棄します。元の一覧が更新されたら古いファイルを再利用しないでください。
- 送信は `OfferClipboardFileAsync(name, data)` で 16 MiB 以下のバッファ 1 件を提供します。複数の場合は `OfferClipboardFilesAsync` に最大 128 件、合計 16 MiB 以下を指定します。受け付けられた後は相手の要求に応じて範囲を送ります。`ClearClipboardOfferAsync()` で提供を終了します。ファイル名・内容や記録型のシリアライズ結果はログに残さないでください。

[ソースと検証範囲](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/tree/v4.0.1)
