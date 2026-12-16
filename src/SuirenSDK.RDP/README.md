# SuirenSDK.RDP

Windows から Windows へ直接接続する .NET 10 用クライアント SDK です。ライブラリには UI、CLI、資格情報の保存機能は含まれません。TLS の証明書検証と Windows SSPI による NLA を使用します。

## 1.3.0 の対応範囲

`RdpJapaneseKeys` に変換・無変換・かな・円記号などのスキャンコードを用意しました。`SendKeyChordAsync` は 1〜16 キーをまとめて送り、すでに押されていたキーを維持します。フォーカスを失ったら `ReleasePressedKeysAsync` で解放できます。`SendCommittedTextAsync` は最大 4096 UTF-16 コード単位の確定文字列を検証してからサロゲートペアを維持して分割送信します。送信途中のキャンセルでは一部が届いている場合があります。`SupportsExtendedMouse` が有効なときは X1/X2 を送れます。`SendScrollAsync` は Windows の符号付き 16 ビットのホイール量を扱います。

`EnableMultifragmentUpdates` はサーバーが対応する場合に 4 MiB までの fast-path 分割更新を受信します。`EnableDrawingOrders` は 24/32 bpp で Order 能力を交換した場合に OpaqueRect、MemBlt、Rev.1 の一時キャッシュを有効にします。どちらも既定は無効です。有効時も描画結果は `RdpBitmap` で届きます。`session.GraphicsStatistics` は累積の矩形数・画素数・画像や描画命令の本体バイト数・デコード時間です。ネットワーク待ちや GUI 描画時間は含みません。

`RdpSession.Completion` は、受信処理や切断操作が検知した最初の終了理由とサーバー通知の数値コードを返します。リモートの終了を検知するにはイベント受信を続けてください。終了処理の完了は `DisposeAsync` で待ちます。`RdpClientOptions.TcpRetryCount` の既定は 0 です。1〜3 を指定すると一時的な TCP 接続失敗を 250・500・1000 ミリ秒の間隔で再試行します。接続期限は延長しません。接続確立後の再接続はアプリが判断し、閉じたセッションの `ReconnectAsync` に改めて資格情報と設定を渡します。

Windows 用 .NET 10 を対象とし、Windows からの直接 TCP 接続、TLS、NLA、単一画面を扱います。初期の実機試験に続いて合成プロトコル試験、ループバック、Windows の描画テストと別プロジェクトからのパッケージ利用試験を行っています。AD 環境の運用投入や追加機能の実機互換性の確認は残っています。

## GUI からの利用例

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
- 単一画面で `EnableDisplayControl = true` を指定した場合、`RdpDisplayControlReady` の後に `await session.RequestDesktopResizeAsync(1280, 720, 125)` で画面サイズと表示スケールを要求できます。幅は 200〜4096 の偶数、高さは 200〜2160、スケールは 100〜500 % です。サーバーが通知した画素数の上限も適用します。確定した寸法は `RdpSessionReactivated.Info` を参照してください。
- RD Gateway、ファイル転送、音声は対象外です。

## テキストのコピーと貼り付け

`EnableClipboardText` は既定で無効です。有効にするときは、信頼できる接続先に限定してください。SDK は OS のクリップボードに触れません。アプリで次の手順に沿って利用者の操作を処理します。

1. `RdpClipboardReady` を待ちます。`RdpClipboardFormatsChanged.HasUnicodeText` でリモートのテキスト提供状況を追跡します。
2. 利用者が貼り付けを選んだときに `await session.RequestClipboardTextAsync()` を呼び、受信ループで `RdpClipboardText.Text` を受け取ります。要求中に内容が変わった場合や拒否された場合は null です。
3. 送信時は利用者が選んだ文字列だけを `await session.OfferClipboardTextAsync(text)` に渡します。形式の応答は `RdpClipboardOfferResult` です。承認後は、相手が要求すると文字列を送信します。提供を取り下げるには null を渡します。

NUL なしの UTF-16 で 16,384 コード単位までです。送受信中の操作は一つずつ完了を待ちます。テキスト本体やイベントのシリアライズ結果をログに記録しないでください。

[ソースと検証範囲](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/tree/v1.3.0)
