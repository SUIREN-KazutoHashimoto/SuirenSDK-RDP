# クリップボードの上限設定とストリーム送信

`RdpClientOptions.ClipboardPolicy` で、SDK から相手への送信と、相手から SDK への受信を別々に設定します。値の単位はバイトです。1 MiB は 1,048,576 バイトです。各形式は既定で無効です。上限の設定だけでは有効になりません。

> **評価時の上限と未確認事項**
>
> - ファイル単体は送受信とも最大 **4 GiB − 1 バイト（4,294,967,295 B、約 4.295 GB）** です。巨大ファイル対応を交渉しない 32 ビットの範囲です。送信は既定で単体 64 MiB、合計 16 MiB のため、1 件でも実効上限は 16 MiB です。
> - 平坦な受信一覧の合計は互換性のため既定で 549,755,813,760 B です。宣言だけで全量を確保・取得しません。アプリで利用者の承認を得てから取得し、承認後の取得を自動化する場合は `MaximumReceiveTotalFileBytes` を **`uint.MaxValue` 以下**に設定し、空き容量に合わせてさらに制限してください。
> - テキスト・画像・HTML・RTF の **100 MiB は形式ごと、送受信の方向ごとの本体上限**です。総メモリ使用量はこれを超えます。Linux の Unicode 合成転送では、送受信 2 セッションと試験データを含むプロセスのピーク作業セットが 603,881,472 B でした。
> - 通常操作への影響は合成試験でのみ確認しました。ストリームの範囲要求は処理中の 1 件に加えて最大 8 件まで受け付けます。追加枠の超過、応答しない I/O、回線の混雑などで画面更新や入力が遅れる場合があり、遅延の上限は保証できません。
> - **実機未確認**。Windows の実利用環境での NTFS 保存、Explorer と RDP の双方向転送、ARM64 ネイティブ動作、実回線の切断、実際の容量不足、4 GiB 近いファイルの全量往復は未確認です。Windows CI の合成試験とは区別してください。

## 画像とバッファ送信の設定例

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

## 大きなファイルをストリームで提供する

1 件でも 64 MiB を超えるファイルには `OfferClipboardStreamsAsync` を使います。複数ファイルの合計が 64 MiB を超える場合も同様です。ファイルの全内容をメモリに読み込む必要はありません。画像やテキストをファイルとして送るときはファイルの上限を使います。

次の例は、ファイルの送受信をそれぞれ単体・合計とも 4,294,967,295 バイトに制限し、他の 4 形式はそれぞれ送受信で 100 MiB を許可します。すべての形式を有効にする例なので、実際の構成では必要な形式と方向に絞ってください。

`RdpClipboardReady` の後で、アプリが選んだ変更不能な内容のストリームを渡します。`confirm` で実際の接続先、送る内容、仮想名と容量を表示し、明示的に承認された場合だけ true を返します。アプリの受信ループは別に動かし、下記の処理の完了を待って受信を止めないでください。

```csharp
using SuirenSDK.RDP;

public static class ClipboardStreamExample
{
    public static RdpClientOptions Options()
    {
        const int payload = 100 * 1024 * 1024;
        return new RdpClientOptions
        {
            EnableClipboardText = true,
            EnableClipboardImages = true,
            EnableClipboardRichText = true,
            EnableClipboardFiles = true,
            ClipboardPolicy = new()
            {
                Send = RdpClipboardKinds.All,
                Receive = RdpClipboardKinds.All,
                MaximumSendTextBytes = payload,
                MaximumReceiveTextBytes = payload,
                MaximumSendImageBytes = payload,
                MaximumReceiveImageBytes = payload,
                MaximumSendHtmlBytes = payload,
                MaximumReceiveHtmlBytes = payload,
                MaximumSendRichTextBytes = payload,
                MaximumReceiveRichTextBytes = payload,
                MaximumSendFileBytes = uint.MaxValue,
                MaximumSendTotalFileBytes = uint.MaxValue,
                MaximumReceiveFileBytes = uint.MaxValue,
                MaximumReceiveTotalFileBytes = uint.MaxValue,
                MaximumFileBytes = uint.MaxValue,
                MaximumTreeBytes = uint.MaxValue
            }
        };
    }

    public static async Task OfferUntilStoppedAsync(
        RdpSession session, Stream source,
        Func<string, long, CancellationToken, ValueTask<bool>> confirm,
        Task stop, CancellationToken token)
    {
        const string name = @"資料\記録.bin";
        token.ThrowIfCancellationRequested();
        if (!await confirm(name, source.Length, token)) return;
        if (stop.IsCompleted) { await stop; return; }

        var lease = await session.OfferClipboardStreamsAsync(
        [
            RdpClipboardStreamUpload.Directory("資料"),
            RdpClipboardStreamUpload.File(name, source)
        ], token);
        try
        {
            Task finished = await Task.WhenAny(stop, session.Completion).WaitAsync(token);
            await finished;
        }
        finally
        {
            await lease.DisposeAsync();
        }
    }
}
```

- `stop` は利用者が提供を終了したとき、相手が拒否したとき、またはクリップボードの所有者が変わったときにアプリが完了させるタスクです。相手が形式を受理しただけでは完了させません。保存完了を伝えるイベントはありません。
- `OfferClipboardStreamsAsync` のトークンは提供開始までが対象です。例では開始後の待機にも同じトークンを使い、`finally` で貸し出しを終了します。`DisposeAsync()` の後も相手に古い形式の広告が残る場合があります。その提供への新たな一覧・内容の要求は拒否されます。すでに確定した返信は届く場合があります。
- セッションごとに 1 つの受信ループで `RdpClipboardOfferResult` と `RdpClipboardFormatsChanged` を追跡し、アプリの操作を直列化します。`ClearClipboardOfferAsync()` はリースを指定できず、状態確認から送信までに所有者が変わると新しい提供まで消すおそれがあります。例では自動で取り下げません。利用者が現在の提供を明示的に取り下げる場合だけ、受理を確認してから呼び出してください。

### 貸し出し中の制約

1. ファイルごとに別の、先頭位置にある読み取り・シーク可能なストリームを用意します。先頭から `Length` までの全体を提供します。親フォルダは子より先に明示し、承認された相対名だけを渡します。送信元のリンクや差し替えの防止はアプリで行います。[フォルダの選択と保存](clipboard-folders.md)も参照してください。
2. SDK は提供時に長さと位置を調べ、受理後に相手から有効な範囲要求が届くと、その部分を読みます。読み取りは 1 度に 1 件です。相手は順不同で同じ範囲を繰り返し要求できます。アプリは貸し出し中の読み書き、位置変更、破棄を避け、他の処理が内容を変更できないようにします。同じ長さのまま内容が変化すると検出できない場合があります。
3. 戻り値の `RdpClipboardStreamOffer` に対する `DisposeAsync()` は新しい読み取りを止め、進行中の読み取りに取消を要求し、アクセスの終了を待ちます。SDK は相手から新しい形式一覧を受け取った時点でも、前の返信を待つ前に貸し出しの取消を要求します。取消に応じないストリームでは待ち時間が伸びます。
4. 切断や提供の失効後も、アプリは `DisposeAsync()` の完了を待ってから元のストリームを再利用・破棄します。SDK が元のストリームを閉じることはありません。入出力エラー、予期しない位置・長さの変化、途中の EOF を検出すると、その提供全体の読み取りを停止し、失敗応答を返します。

## 有効な値と適用順

| `RdpClipboardPolicy` のプロパティ | 既定 | 設定できる範囲 |
| --- | --- | --- |
| `MaximumSendTextBytes` / `MaximumReceiveTextBytes` | 各 32,770 バイト | 2 バイト〜100 MiB の偶数。終端を含む |
| `MaximumSendImageBytes` / `MaximumReceiveImageBytes` | 各 4 MiB | 12 バイト〜100 MiB |
| `MaximumSendHtmlBytes` / `MaximumReceiveHtmlBytes` | 各 4 MiB | 1 バイト〜100 MiB |
| `MaximumSendRichTextBytes` / `MaximumReceiveRichTextBytes` | 各 4 MiB | 1 バイト〜100 MiB |
| `MaximumSendFileBytes` | 64 MiB | 1〜4,294,967,295 バイト |
| `MaximumSendTotalFileBytes` | 16 MiB | 1〜4,294,967,295 バイト。バッファ送信は合計最大 64 MiB |
| `MaximumReceiveFileBytes` | 4,294,967,295 バイト | 1〜4,294,967,295 バイト |
| `MaximumReceiveTotalFileBytes` | 549,755,813,760 バイト | 1〜549,755,813,760 バイト |
| `MaximumFileBytes` | 4,294,967,295 バイト | 0〜4,294,967,295 バイト。両方向の単体制限 |
| `MaximumTreeBytes` | 4,294,967,295 バイト | 0〜4,294,967,295 バイト。両方向のツリー合計制限 |

方向別上限は 0 を指定できません。範囲外の設定は接続前に拒否されます。`MaximumFileBytes` と `MaximumTreeBytes` に 0 を指定すると、その制限が適用される範囲では空ファイルだけを許可します。形式や方向を無効にするには、有効化設定を外すか `Send`・`Receive` で許可しないようにします。

### ファイルの数え方

- 1 件の上限は方向別の単体上限と `MaximumFileBytes` の小さい方です。合計は 1 回の一覧に含まれる通常ファイルの宣言サイズです。ツリーとストリーム送信には `MaximumTreeBytes` も適用し、最も小さい上限を使います。フォルダを含む件数は 1 一覧で最大 128 件です。
- 既定の送信では合計 16 MiB が先に効き、1 件でも 16 MiB までです。例えば 24 MiB のファイル 1 件を送るには、他が既定なら送信合計を 24 MiB 以上にします。100 MiB のファイルにはストリームを使い、送信の単体と合計の両方を 100 MiB 以上にします。`OfferClipboardFileAsync`、`OfferClipboardFilesAsync`、`OfferClipboardTreeAsync` は元データをコピーするため、設定を上げても合計最大 64 MiB です。
- 受信合計の既定値は従来の単一階層の上限である 128 件 × 4,294,967,295 バイトです。ツリーの受信合計は最大 4,294,967,295 バイトです。相手の一覧を受け取っても全体の内容は確保しません。保存先の空き容量や利用者の承認に合わせて制限してください。再要求、再試行、別の一覧にまたがる通信量は累積しません。
- [能力交換](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/7718c8c9-798d-4788-bb75-64afdc913869)で巨大ファイル対応の `CB_HUGE_FILE_SUPPORT_ENABLED` は広告しません。相手が対応していても 4 GiB 以上の単一ファイルは扱えません。サイズと位置の上位 32 ビットが非ゼロなら拒否します。[範囲要求](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/cbc851d3-4e68-45f4-9292-26872a9209f2)は既定 64 KiB、最大 1 MiB です。末尾の返信は残量までです。

### テキスト・画像・HTML・RTF の数え方

- Unicode テキストは UTF-16LE の本文と終端 NUL 2 バイトを数えます。式は `2L * (text.Length + 1L)` です。既定の本文は 16,384 コード単位、100 MiB に設定すると最大 52,428,799 コード単位です。サロゲートペアは 2 単位です。空文字列は 2 バイト、null は提供の取り下げです。アプリが渡す本文に NUL を含めたり、終端を追加したりしないでください。
- CF_DIB は画像の形式データ全体、HTML Format と Rich Text Format は各形式のバイト列全体を数えます。CLIPRDR ヘッダー 8 バイトと宣言長外の互換用 4 バイトは除きます。HTML と RTF は長い形式名の交渉が必要です。SDK の長さ検査だけで内容の安全性を判断せず、画像の展開量や外部参照なども確認してください。

## 操作の応答性とメモリ

大きな返信とストリーム読み取りは受信ループから切り離し、返信を 1 件ずつ処理します。ストリームの返信中は小さな `FILECONTENTS_REQUEST` を先頭の要求に加えて最大 8 件まで受け付け、到着順に処理します。追加枠を使い切った後の要求や他のクリップボード処理では、先の返信が終わるまで受信ループも待つため、後続の画面更新や所有者変更の検知が遅れる場合があります。

通常入力と共通の書き込みロックは、最大 1,600 バイトの断片を含む MCS パケットごとに解放します。断片の間に入力を送れますが、同じ回線を共有し、書き込み自体の待ち時間もかかります。低速なストリーム、回線の混雑、文字列変換やメモリ回収で操作が遅れることがあります。処理順の公平性や最大待ち時間は保証しません。

100 MiB は各形式の本体の上限です。接続時にはその容量を予約せず、要求済みの形式の成功応答だけが設定に応じて通常の受信枠を超えられます。分割されたヘッダーを検査し、到着量に応じてバッファを拡張します。テキスト・画像・HTML・RTF は最終的に本体全体を保持します。100 MiB のテキスト受信では、受信配列と変換後の文字列だけで一時的に約 200 MiB になる場合があります。

1 セッションで有効な送信側の提供は最大 1 つです。提供中のデータと相手からの要求・範囲返信用のデータが併存し、提供の更新中は新旧のコピーが重なる場合があります。アプリの元データや待機中の呼び出し、拡張前後の配列、保持したイベント、別セッションのメモリも加わります。設定値だけではアプリ全体の最大使用量を保証できません。

大きなデータの準備は通常入力の書き込みロックを使いませんが、呼び出し元で同期的に動く区間があります。UI スレッドで長い処理を待たせず、処理済みのイベントを保持し続けないでください。[実機の確認項目](release-5.1.0-beta.2.md)を参照してください。

## 拒否・取消・失敗

- 送信上限超過は提供前に `ArgumentException` またはその派生例外で拒否し、以前の有効な提供は自動で撤回しません。
- 受信ファイル一覧が容量制限を超えると `Success=false`、`FailureCode="FilePolicy"` で全体を拒否します。不正な上位サイズは `FileDescriptor` です。テキスト・画像・HTML・RTF の受信上限超過や宣言長の不整合は不正メッセージとしてセッションを終了します。これらの形式に範囲要求や途中再開はありません。
- 受信ファイルの取消時は保留中の要求を `CancelClipboardFileRequestAsync()` で破棄し、ダウンロードオブジェクトを破棄します。セッションの読み取り中に `ReadEventAsync` のトークンを取り消すと接続が終了するため、転送用の取消と分けます。途中切断や容量不足でもアプリ所有のストリームに部分出力が残る場合があります。完了と必要なハッシュを確認するまで使用せず、アプリ自身の出力だけを削除または隔離してください。
