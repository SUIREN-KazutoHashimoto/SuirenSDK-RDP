# クリップボードの画像とファイルの上限を設定する

`RdpClientOptions.ClipboardPolicy` で、SDK から相手への送信と、相手から SDK への受信を別々に設定します。値の単位はバイトです。1 MiB は 1,048,576 バイトです。各形式は既定で無効です。上限の設定だけでは有効になりません。

## 設定例

この例は画像の送受信を 64 MiB まで許可します。24 MiB（25,165,824 バイト）の CF_DIB も範囲内です。送信ファイルは 1 件 24 MiB、1 回の一覧で合計 48 MiB まで、受信ファイルは 1 件 32 MiB、合計 96 MiB までです。拡張子の制限は通常ファイルに適用します。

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

接続時に `Options()` の戻り値を渡します。`RdpClipboardReady` を待ち、利用者が選んだ内容と接続先を確認してから送信します。`ReceiveOnly24MiB()` はすべての送信を禁止し、画像の受信上限だけを 24 MiB に下げる別の構成です。`HasDib` が届いても自動取得せず、明示操作で `RequestClipboardDataAsync(RdpClipboardFormat.Dib)` を呼び、イベントループで `RdpClipboardData.Success` を確認します。受信データは信頼せず、画像の幅、高さ、行幅、展開後サイズもアプリで検証してください。ファイルの送受信例は[フォルダ転送](clipboard-folders.md)を参照してください。

## 有効な値と適用順

| `RdpClipboardPolicy` のプロパティ | 既定 | 設定できる範囲 |
|---|---|---|
| `MaximumSendImageBytes` | 4 MiB | 12 バイト〜64 MiB |
| `MaximumReceiveImageBytes` | 4 MiB | 12 バイト〜64 MiB |
| `MaximumSendFileBytes` | 64 MiB | 1 バイト〜64 MiB |
| `MaximumSendTotalFileBytes` | 16 MiB | 1 バイト〜64 MiB |
| `MaximumReceiveFileBytes` | 4,294,967,295 | 1〜4,294,967,295 バイト |
| `MaximumReceiveTotalFileBytes` | 549,755,813,760 | 1〜549,755,813,760 バイト |
| `MaximumFileBytes` | 4,294,967,295 | 0〜4,294,967,295 バイト。従来の双方向の単体制限 |
| `MaximumTreeBytes` | 4,294,967,295 | 0〜4,294,967,295 バイト。ツリーの双方向の合計制限 |

- 新しい 6 項目では 0、負数、範囲を超える値を接続前のオプション検証で拒否します。無制限を意味する値はありません。転送を止めるには `Send`・`Receive` から対象形式を外します。既存の 0 指定は、該当する制限の範囲で空ファイルだけを許可します。
- ファイル 1 件ごとに、その方向の単体上限と `MaximumFileBytes` の小さい方を適用します。合計は方向別の上限と、ツリーの場合は `MaximumTreeBytes` の両方で判定します。既定の送信では合計 16 MiB により 1 件も実質 16 MiB までです。単体だけを上げても合計の制限は残ります。
- 合計は 1 回の提供または相手の 1 一覧にある通常ファイルの宣言サイズです。フォルダを含め最大 128 項目です。従来の単一階層の受信では最大 128 件 × 4,294,967,295 バイト、ツリー受信では合計 4,294,967,295 バイトまでです。巨大な一覧の内容を一括確保しません。実運用では保存先と空き容量に合わせて制限を下げてください。同じ範囲の再要求、再試行、複数回の提供は累積しないため、通信量やディスク消費量の管理はアプリでも行ってください。
- 画像は CF_DIB の本体全体です。CLIPRDR ヘッダー 8 バイトと宣言長外の互換用 4 バイトは含みません。BMP ファイルや PNG のサイズ、デコード後のメモリ消費量とは異なります。画像をファイルとして送ればファイル制限を適用します。HTML と RTF は各 4 MiB のままです。デスクトップ描画にも影響しません。

## 通信とメモリの境界

[MS-RDPECLIP の能力交換](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/7718c8c9-798d-4788-bb75-64afdc913869)で `CB_HUGE_FILE_SUPPORT_ENABLED`（0x20）は広告しません。相手が広告しても有効になりません。ファイルサイズの上位 32 ビットが非ゼロの記述子を拒否します。[範囲要求](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/cbc851d3-4e68-45f4-9292-26872a9209f2)の位置は 64 ビット形式です。上位ワードが非ゼロの要求は拒否します。ファイルごとのチャンクは既定 64 KiB、最大 1 MiB で、末尾は残りの長さに切り詰めます。4 GiB 以上のファイルは転送できません。

画像の要求中に限り、対応する成功応答の上限を変更します。分割されたヘッダーも検査し、仮想チャネルは受信量に応じてバッファを拡張します。完成した画像全体はメモリに残ります。送信側も承認済みの画像またはファイル群をコピーして保持します。上限は本体の長さを制限します。アプリの元データ、再確保中の新旧配列、前回のイベント、並行セッションなどが重なると使用メモリはこの値を超えます。処理済みのイベントを保持せず、送信を終えたら `ClearClipboardOfferAsync` で提供を終了します。

## 拒否・取消・失敗

- 送信上限超過は提供前に `ArgumentException` またはその派生例外で拒否し、以前の有効な提供は自動で撤回しません。撤回には明示操作が必要です。
- ファイル一覧が上限を超えると `Success=false`、`FailureCode="FilePolicy"` で全体を拒否します。不正な上位サイズは `FileDescriptor` です。画像応答の上限超過や宣言長の不整合は不正メッセージとしてセッションを終了します。画像にはファイルのような範囲要求・途中再開はありません。
- 一覧変更で失効した応答を保存しないでください。ファイルの取消時は保留中の要求を `CancelClipboardFileRequestAsync` で破棄し、転送を破棄します。途中切断や容量不足でもアプリ所有のストリームに部分出力が残る場合があります。完了と必要なハッシュを確認するまで使用せず、アプリ自身の出力だけを削除または隔離してください。
