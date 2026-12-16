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
- 読み取りのキャンセルはセッションを終了します。アプリ側でキャンセルと `RdpException` を処理してください。
- `RdpClientOptions.BitsPerPixel` は 16（既定）／24／32 を指定できます。実際の値は `session.Info.BitsPerPixel` で確認します。
- `ReceivePointerUpdates = true` にすると、`RdpPointerShape`（最大 32 × 32 の BGR24 と AND マスク）、`RdpSystemPointer`、`RdpPointerPosition` が届きます。
- 固定単一画面に対応します。RD Gateway、動的な解像度変更、クリップボード、音声は対象外です。

[ソースと検証範囲](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/tree/impl/rdp-v0.1-alpha)
