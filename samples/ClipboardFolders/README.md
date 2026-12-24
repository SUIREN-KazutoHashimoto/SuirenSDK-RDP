# Windows アプリで承認したフォルダを受け取る

[ClipboardStorage.cs](ClipboardStorage.cs) を .NET 10 アプリに含めます。SDK は保存先を開きません。アプリが利用者の操作で保存先を選び、今回の受信専用の新しいフォルダ名を決めます。保存先には、ドライブの割り当てが信頼できるローカル固定 NTFS 上で、他者が書き込めない作業領域を使ってください。UNC、ネットワークドライブ、SUBST、リンクを含む経路は対象外です。管理者権限は不要です。

接続時に `EnableClipboardFiles` を有効にします。利用者が貼り付けを選んだときに `RequestClipboardTreeAsync` を呼び、既存の受信ループで `RdpClipboardTreeList` を待ちます。`approve` は、利用者が選んだ保存先と開いたハンドルから得たボリューム GUID 付きの実際の保存先、新しいフォルダ名、今回の一覧、ファイルごとのサイズと合計を安全に表示し、明示承認を取得するアプリの関数です。拒否時には何も作成しません。

```csharp
using SuirenSDK.RDP;

static async Task SaveSelectionAsync(RdpSession session, RdpClipboardTreeList list,
    string selectedDirectory, string newFolderName,
    Func<string, string, string, RdpClipboardTreeList, bool> approve,
    Func<CancellationToken, ValueTask<RdpClipboardFileChunk>> nextChunkAsync,
    CancellationToken token)
{
    if (!list.Success || list.Entries.Count == 0) return;
    using var root = ClipboardStorage.PinLocalRoot(selectedDirectory);
    if (!approve(selectedDirectory, root.CanonicalPath, newFolderName, list)) return;

    await root.SaveApprovedAsync(newFolderName, list, async (download, ct) =>
    {
        while (!download.Complete)
        {
            await download.RequestNextAsync(session, token: ct);
            try
            {
                var chunk = await nextChunkAsync(ct);
                await download.AppendAsync(chunk, ct);
            }
            catch (Exception transfer)
            {
                if (session.IsActive)
                {
                    try { await session.CancelClipboardFileRequestAsync(CancellationToken.None); }
                    catch (Exception cancel) { throw new AggregateException(transfer, cancel); }
                }
                throw;
            }
        }
    }, token);
}
```

- `nextChunkAsync` はアプリの単一の受信ループが受け取る今回の `RdpClipboardFileChunk` を、失敗応答も含めて返します。待機中の切断、タイムアウトや取消では必ず例外を返してください。上の処理を受信ループの外で実行し、同時に複数の要求を開始しないでください。受信ループ内で次のイベントを待つと処理が止まります。
- 一覧が変わったら承認待ちの操作も含めて取り消し、新しい一覧を取得します。転送固有の取消トークンは受信ループの `ReadEventAsync` から独立させます。セッション読み取りの途中での取消は切断につながります。
- `PinLocalRoot` は実際に開いたドライブのボリューム GUID、種別、NTFS を確認し、ドライブ直下から選択先まで全ハンドルを保持します。選択先はドライブ直下から最大 128 要素までです。正規名と一致しない別名、再解析点は拒否します。承認時に `CanonicalPath` を必ず表示し、意図と異なる場合は中止してください。承認したルートは 1 回限りです。保存中の `Dispose` では処理中のハンドルを閉じません。中止は取消トークンで伝えます。
- [NtCreateFile](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntcreatefile) に検査済みの名前を 1 要素ずつ渡します。保存先以下はすべて `FILE_CREATE` で新規作成し、同名のファイルやフォルダがあれば中止します。既存のフォルダへの統合、上書き、フルパスへの再変換は行いません。
- すべての新規項目を共有なしで開いたまま転送します。途中で失敗した場合、作成した項目だけを子から順に [ハンドルで削除](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_disposition_info) します。削除にも失敗した場合は `AggregateException` で元の例外と削除エラーを通知します。転送先に別の項目が追加されても再帰削除しません。
- 転送中に名前が見えることがあります。正常終了するまで出力を利用しないでください。プロセスの強制終了、電源断、削除エラーで残った項目は隔離し、別の新しいフォルダで最初からやり直します。この例は部分ファイルを再利用しません。既存の `ResumeAsync` を使う場合は利用者が選択した部分ストリームと信頼できる既知の SHA-256 が必要です。
- 受信内容は未検証です。自動的に開いたり実行したりしないでください。アプリの保存ポリシー、空き容量の確認、マルウェア対策、必要な出所情報の付与は別途行ってください。

## 送信する場合

[ClipboardSelection.cs](ClipboardSelection.cs) の `OfferApprovedAsync` に、利用者が承認した仮想相対名とアプリが安全に開いて保持しているストリームを親から順に渡します。フォルダは `null`、通常ファイルは先頭位置にある読み取り・シーク可能なストリームです。選択を取り消すときは `ClearClipboardOfferAsync` で提示を終了します。

接続に使う `options.ClipboardPolicy` を同じ呼び出しの `policy: options.ClipboardPolicy` に指定すると、単体・合計上限を読み込み前に各ストリームへ適用します。省略時は既定の送信合計 16 MiB を使用します。送信済みの内容は相手から回収できません。途中で拒否された場合、既に読み込んだストリームは先頭へ戻してから再承認してください。拡張子や相手先、送信権限は読み込み前にアプリでも確認します。[上限の例](../../docs/clipboard-limits.md)を参照してください。
