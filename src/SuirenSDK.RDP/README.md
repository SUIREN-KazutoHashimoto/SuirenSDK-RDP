# SuirenSDK.RDP 5.1.0-beta.2

Windows 向け .NET 10 RDP クライアント SDK です。GUI と CLI は含みません。既定では TLS 証明書検証と Windows SSPI による NLA を使用します。

> **評価時の上限と未確認事項**
>
> - ファイル単体は送受信とも最大 **4 GiB − 1 バイト（4,294,967,295 B、約 4.295 GB）** です。巨大ファイル対応を交渉しない 32 ビットの範囲です。送信は既定で単体 64 MiB、合計 16 MiB のため、1 件でも実効上限は 16 MiB です。
> - 平坦な受信一覧の合計は互換性のため既定で 549,755,813,760 B です。宣言だけで全量を確保・取得しません。アプリで利用者の承認を得てから取得し、承認後の取得を自動化する場合は `MaximumReceiveTotalFileBytes` を **`uint.MaxValue` 以下**に設定し、空き容量に合わせてさらに制限してください。
> - テキスト・画像・HTML・RTF の **100 MiB は形式ごと、送受信の方向ごとの本体上限**です。総メモリ使用量はこれを超えます。Linux の Unicode 合成転送では、送受信 2 セッションと試験データを含むプロセスのピーク作業セットが 603,881,472 B でした。
> - 通常操作への影響は合成試験でのみ確認しました。ストリームの範囲要求は処理中の 1 件に加えて最大 8 件まで受け付けます。追加枠の超過、応答しない I/O、回線の混雑などで画面更新や入力が遅れる場合があり、遅延の上限は保証できません。
> - **実機未確認**。Windows の実利用環境での NTFS 保存、Explorer と RDP の双方向転送、ARM64 ネイティブ動作、実回線の切断、実際の容量不足、4 GiB 近いファイルの全量往復は未確認です。Windows CI の合成試験とは区別してください。

## 5.1.0-beta.2 の変更

利用者が承認したファイルを `OfferClipboardStreamsAsync` で提供できます。設定により単体・合計とも 4 GiB − 1 バイトまで扱えます。テキスト・画像・HTML・RTF は送受信の上限を各 100 MiB まで個別に指定できます。既定のままなら有効な形式も上限も変わりません。[導入と実機での確認項目](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.1.0-beta.2/docs/release-5.1.0-beta.2.md)

## 5.1.0-beta.1 の変更

アプリで選択・承認した階層を `OfferClipboardTreeAsync` で提供し、`RequestClipboardTreeAsync` で一覧を要求できます。従来の平坦なファイル API は階層を拒否します。転送は既定で無効です。保存先を明示的に選び、再解析点と既存項目を避け、途中失敗時の部分出力は破棄または隔離してください。Windows Explorer との実機往復は未確認です。

## 5.0.0 の変更

接続失敗時は `RdpFailureReport.FromException(error)`、セッション中は `session.FailureReport` で最初の障害を取得します。履歴とローカル保存はどちらも既定で無効です。ファイル転送の失敗時は一覧またはチャンクの `Success` と `FailureCode` を確認してください。

Classic のリサイズ処理を修正し、旧画面の更新が混入せず、512 矩形を超える再描画でも接続が続くことを合成セッションで確認しました。上限は 1 更新 4,096 矩形かつ 4,194,304 画素です。実機での再試験は行っておらず、報告された切断の原因と解消は未確認です。AVC、ClearCodec、Windows のチャネル通知にも互換性修正を含みます。

[受信ループと移行例](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.0.0/docs/developer-v5.md)・[診断と保持期限](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.0.0/docs/diagnostics-v5.md)

[過去の版ごとの変更記録](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.0.0-beta.8/src/SuirenSDK.RDP/README.md)

## 機能の選択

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
| クリップボード | クリップボードはすべて既定で無効です。`EnableClipboardImages` は CF_DIB、`EnableClipboardRichText` は HTML Format と Rich Text Format、`EnableClipboardFiles` は通常ファイルとフォルダ内のファイルの範囲転送を有効にします。テキストには従来の `EnableClipboardText` を指定してください。形式ごとの受信はアプリが要求した場合に限ります。SDK は OS のクリップボードやファイルを開きません。 |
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

`MaximumSendTextBytes` と `MaximumReceiveTextBytes` は UTF-16LE の終端 2 バイトを含みます。既定は 32,770 バイト（本文 16,384 コード単位）、設定範囲は 2 バイトから 100 MiB までの偶数です。アプリからは NUL を含まない文字列を渡します。空文字列は 2 バイトの提供、null は取り下げです。テキスト本体やイベントのシリアライズ結果をログに記録しないでください。

## 画像・書式付きテキストとファイル

`RdpClipboardReady` の後で、利用者が選んだデータに限り提供・要求します。応答はイベントの受信ループで処理します。送信と受信を同時に開始せず、前の応答を待ってください。

- `RdpClipboardFormatsChanged` で `HasDib`、`HasHtml`、`HasRichText` を確認します。`RequestClipboardDataAsync(format)` に対する `RdpClipboardData.Success` が真なら `Data` が形式本来のバイト列です。`OfferClipboardDataAsync(format, data)` で提供できます。各形式は既定 4 MiB、最大 100 MiB です。最小値は CF_DIB が 12 バイト、HTML と RTF が各 1 バイトです。HTML と RTF は長い形式名の交渉が必要です。信頼できない内容を直接描画・実行しないでください。
- `HasFiles` が真なら `RequestClipboardFilesAsync()` で一覧を取得できます。`RdpClipboardFileList.Files` の各要素は表示名とサイズです。単一階層でサイズが既知の 4 GiB 未満の通常ファイルに限り、最大 128 件まで扱います。受信側で保存先を決定し、相手の表示名をパスに使用しないでください。
- 利用者が選択した一覧の要素をそのまま `RequestClipboardFileChunkAsync(file, offset)` に渡します。既定は 64 KiB、最大 1 MiB です。成功した `RdpClipboardFileChunk` の `BytesThrough` を次の開始位置にし、`IsLast` で終了します。空ファイルは一覧のサイズ 0 で完了です。`CancelClipboardFileRequestAsync()` は未着の応答を破棄します。元の一覧が更新されたら古いファイルを再利用しないでください。
- 送信は `OfferClipboardFileAsync(name, data)` でバッファ 1 件を提供します。複数の場合は `OfferClipboardFilesAsync` に最大 128 件、合計は既定 16 MiB、設定で最大 64 MiB まで指定できます。受け付けられた後は相手の要求に応じて範囲を送ります。`ClearClipboardOfferAsync()` で提供を終了します。ファイル名・内容や記録型のシリアライズ結果はログに残さないでください。

### ストリームを貸し出す場合

1. `EnableClipboardFiles` と送信の `Files` を許可します。接続先、仮想名、内容と容量を利用者が確認した後で、`RdpClipboardStreamUpload.Directory` と `File` を親から順に `OfferClipboardStreamsAsync` へ渡します。各ファイルに先頭位置の読み取り・シーク可能な専用ストリームを用意し、内容を固定します。送信の既定は単体 64 MiB、合計 16 MiB です。大きなファイルには両方の設定を確認します。
2. 戻り値の `RdpClipboardStreamOffer` を保管します。受信ループは 1 セッションに 1 つです。`RdpClipboardOfferResult.Accepted` は形式の受理を示し、保存完了の通知はありません。相手は同じ範囲を再要求できます。
3. 取消・終了時は `await lease.DisposeAsync()` で新しい読み取りを止め、読み取り中の処理が終わるまで待ちます。SDK は元のストリームを閉じません。貸出終了までアプリでも読み書き・シーク・破棄を避けます。まだこの提供が受理済みで有効なら、別途 `ClearClipboardOfferAsync()` で形式を取り下げます。応答に確定した分は届く場合があります。

## クリップボードの上限設定

`RdpClientOptions.ClipboardPolicy` の構成例です。送受信とも画像は 64 MiB までなので 24 MiB の DIB も扱えます。利用者の明示承認後に要求・提供してください。

```csharp
using SuirenSDK.RDP;

public static class ClipboardLimitsExample
{
    private const int MiB = 1024 * 1024;

    public static RdpClientOptions Options() => new()
    {
        EnableClipboardImages = true,
        EnableClipboardFiles = true,
        ClipboardPolicy = new()
        {
            Send = RdpClipboardKinds.Image | RdpClipboardKinds.Files,
            Receive = RdpClipboardKinds.Image | RdpClipboardKinds.Files,
            MaximumSendImageBytes = 64 * MiB,
            MaximumReceiveImageBytes = 64 * MiB,
            MaximumSendFileBytes = 24L * MiB,
            MaximumSendTotalFileBytes = 48L * MiB,
            MaximumReceiveFileBytes = 32L * MiB,
            MaximumReceiveTotalFileBytes = 96L * MiB,
            FileExtensions = ".txt;.bin;.png"
        }
    };

    public static RdpClientOptions ReceiveOnly24MiB()
    {
        var options = Options();
        return options with
        {
            ClipboardPolicy = options.ClipboardPolicy with
            {
                Send = RdpClipboardKinds.None,
                MaximumReceiveImageBytes = 24 * MiB
            }
        };
    }

    public static ValueTask OfferApprovedImageAsync(
        RdpSession session, ReadOnlyMemory<byte> dib, CancellationToken token) =>
        session.OfferClipboardDataAsync(RdpClipboardFormat.Dib, dib, token);
}
```

方向別の単体と合計に加え、`MaximumFileBytes` は両方向の単体、`MaximumTreeBytes` は両方向のツリー合計を制限します。各制限の小さい方を採用します。4 GiB 以上の単一ファイルと自動再開には対応しません。上限は本体のバイト数で、アプリ側の元データ、コピーや再確保を含む総メモリの上限ではありません。

テキストや画像などの受信上限超過はセッションの終了につながります。ファイル一覧の容量超過は `FilePolicy` で一覧全体を拒否します。大きな返信では最大 1,600 バイトの断片ごとに通常入力の送信機会があります。次のクリップボード処理は待機し、回線やメモリ負荷によっては入力や描画にも遅延が生じます。

[ストリームの例、設定範囲と失敗時の処理](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.1.0-beta.2/docs/clipboard-limits.md)・[フォルダの例](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.1.0-beta.2/docs/clipboard-folders.md)
