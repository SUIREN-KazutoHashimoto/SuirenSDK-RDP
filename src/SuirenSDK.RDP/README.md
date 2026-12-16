# SuirenSDK.RDP

Windows から Windows へ直接接続する .NET 10 用クライアント SDK です。ライブラリには UI、CLI、資格情報の保存機能は含まれません。TLS の証明書検証と Windows SSPI による NLA を使用します。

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

    while (!cancellationToken.IsCancellationRequested)
    {
        var update = await session.ReadEventAsync(cancellationToken);
        if (update is RdpBitmap bitmap)
            await paint(bitmap);
    }
}
```

- `RdpBitmap.Bgra32` は左上原点、行優先の BGRA32 矩形です。描画位置は `X` と `Y`、サイズは `Width` と `Height` です。
- ログオン通知は `RdpLogonNotification` で確認します。キーボードとマウスの入力にはセッションの `SendKeyAsync` と `SendPointerAsync` を使用します。
- `KeyboardLayout = 0x0411` で JIS を選択します。リモート IME には `SendKeyAsync` を使います。ローカル IME で確定済みの文字列は `session.Info.SupportsUnicodeInput` を確認し `SendTextAsync` で送れます（1 回 1〜64 UTF-16 コード単位）。同じ操作を二重送信しないでください。未確定の変換状態や候補は転送しません。
- `SendPauseAsync()` は Pause キーの押下と解放をまとめて送ります。`SendWheelAsync(x, y, delta)` の 1 ノッチは 120 で、正数は上方向です。横方向は `SupportsHorizontalWheel` が真のときに `horizontal: true` を指定します（正数は右）。
- `RdpSessionDeactivated` では入力を止めて画面を消し、読み取りを続けます。`RdpSessionReactivated.Info` のサイズで描画領域を作り直します。古い入力の再送は行いません。
- `RdpException.ServerErrorInfo` はサーバー通知がある場合だけ切断コードを返します。`IsClosed` の後に `await session.ReconnectAsync(credential, options)` で同じ接続先へ新しい TLS・NLA 接続を開始できます。資格情報や証明書の承認は引き継ぎません。以前の Windows セッションへの復帰は保証されません。
- 読み取りのキャンセルはセッションを終了します。アプリ側でキャンセルと `RdpException` を処理してください。
- `RdpClientOptions.BitsPerPixel` は 16（既定）／24／32 を指定できます。実際の値は `session.Info.BitsPerPixel` で確認します。
- `ReceivePointerUpdates = true` にすると、`RdpPointerShape`（最大 32 × 32 の BGR24 と AND マスク）、`RdpSystemPointer`、`RdpPointerPosition` が届きます。
- 単一画面で `EnableDisplayControl = true` を指定した場合、`RdpDisplayControlReady` の後に `await session.RequestDesktopResizeAsync(1280, 720, 125)` で画面サイズと表示スケールを要求できます。幅は 200〜4096 の偶数、高さは 200〜2160、スケールは 100〜500 % です。サーバーが通知した画素数の上限も適用します。確定した寸法は `RdpSessionReactivated.Info` を参照してください。
- RD Gateway、クリップボード、音声は対象外です。

[ソースと検証範囲](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/tree/impl/rdp-v0.1-alpha)
