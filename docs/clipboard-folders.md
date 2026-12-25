# クリップボードでフォルダを送受信する

5.1.0-beta.2 は Windows 向けの .NET 10 SDK です。フォルダの選択、内容の確認、コピー操作、保存先の選択はアプリが担当します。SDK は OS のクリップボードやディスクを監視せず、フォルダを列挙しません。CLI のファイル転送は無効です。

## 選んだ項目を送る

`EnableClipboardFiles = true` を指定して接続し、`RdpClipboardReady` を待ちます。送信元のフォルダをアプリが読み込む場合は、承認済みのルートを固定し、配下の各項目をリンクをたどらず検査・オープンしてください。シンボリックリンク、ジャンクション、その他の再解析ポイント、出所を確認できないハードリンクは対象外にします。検査後に文字列から開き直すと差し替えが可能です。自動探索やパスの貼り付けで送信せず、今回送る名前、件数、合計サイズ、接続先を提示し、利用者の承認を得ます。

```csharp
using SuirenSDK.RDP;

public static class FolderOffer
{
    public static RdpClientOptions Options() => new()
    {
        EnableClipboardFiles = true,
        ClipboardPolicy = new()
        {
            Send = RdpClipboardKinds.Files,
            Receive = RdpClipboardKinds.Files,
            FileExtensions = ".txt",
            MaximumFileBytes = 8 * 1024 * 1024,
            MaximumTreeBytes = 16 * 1024 * 1024
        }
    };

    public static ValueTask SendApprovedAsync(RdpSession session, ReadOnlyMemory<byte> first,
        ReadOnlyMemory<byte> second, CancellationToken token) =>
        session.OfferClipboardTreeAsync([
            RdpClipboardTreeUpload.Directory("資料"),
            RdpClipboardTreeUpload.Directory(@"資料\空"),
            RdpClipboardTreeUpload.File(@"資料\説明.txt", first),
            RdpClipboardTreeUpload.Directory("控え"),
            RdpClipboardTreeUpload.File(@"控え\説明.txt", second),
            RdpClipboardTreeUpload.File("空.txt", ReadOnlyMemory<byte>.Empty)
        ], token);
}
```

- `Directory` で空フォルダも列挙します。パスは選択した最上位名から始まる表示用の相対名です。ローカルのドライブ名、親フォルダ、UNC パス、資格情報は渡しません。
- この例では単体とツリー合計にも従来の双方向上限を設定しています。方向別の設定で拡張するときはこの 2 項目も見直してください。
- 送信処理が返るまではバッファを変更しません。アプリ所有のストリームを渡す[アプリ実装例](../samples/ClipboardFolders/ClipboardSelection.cs)は、先頭位置にある読み取り・シーク可能なストリームを上限内で読み込み、開いたまま返します。コピー中にも内容が変わらないよう、アプリ側で保護してください。
- `RdpClipboardOfferResult.Accepted` は形式の受理を示します。保存完了の通知はありません。受理後、相手はコピー済みデータのサイズや範囲を繰り返し要求できます。操作を終えたら `ClearClipboardOfferAsync()` で提供を終了します。相手に届いたデータは撤回できません。

### 大きなフォルダを送る

上の例の `OfferClipboardTreeAsync` は、選択内容を合計 64 MiB までコピーします。合計がそれを超える場合は [ストリーム送信の設定とコード例](clipboard-limits.md) に従い、`MaximumSendFileBytes` と `MaximumSendTotalFileBytes` を必要な範囲で引き上げて `OfferClipboardStreamsAsync` を使います。上の例で指定した `MaximumFileBytes` と `MaximumTreeBytes` も有効です。

- `RdpClipboardStreamUpload.Directory` で親を先に宣言します。`RdpClipboardStreamUpload.File` には承認した仮想相対名と、ファイルごとに別の読み取り・シーク可能なストリームを渡します。位置は 0 が必須で、全体が提供対象です。アプリは送信元を固定し、同じ長さのまま書き換える操作も防いでください。
- SDK は提供時に長さと位置を確認し、相手が受理後に要求した範囲を読み取ります。要求の順序や回数は保証されません。途中の EOF、読み取りエラー、位置や長さの異常を検知すると、その提供全体の読み取りを停止します。
- 開始時の取消トークンは提供開始後の読み取りには使われません。終了時は切断後も必ず `await lease.DisposeAsync()` で新規読み取りを止め、進行中の読み取りの終了を待ちます。それまでアプリもストリームを操作せず、終了後に所有者のアプリが閉じます。形式は今回の提供が受理済みで有効な場合に限って別途取り下げます。確定済みの応答は相手に届くことがあります。

## 一覧を受け取り、承認したデータだけを保存する

1. `RdpClipboardFormatsChanged.HasFiles` が真になり、利用者が貼り付けを選んだら `await session.RequestClipboardTreeAsync(token)` を呼びます。受信ループはセッションにつき 1 つです。この呼び出しではデータ本体を要求しません。
2. `RdpClipboardTreeList.Success` が偽なら `FailureCode` を確認して中止します。不正な項目が 1 件でもあれば一覧全体を拒否します。`FileListCount`、`FileListLength`、`FileListPadding`、`FileDescriptor`、`FileName`、`FilePolicy`、`OfferChanged`、`RemoteRejected` のほか、未知の理由でも失敗として扱います。
3. 成功時も `Entries` の `RelativePath` は信頼できない入力です。保存先に連結せず、表示時にはエスケープしてください。件数、内訳、容量、保存先を提示し、利用者の明示承認を得ます。保存例は [Windows アプリのサンプル](../samples/ClipboardFolders/README.md) を参照してください。選択先ハンドルの配下に専用フォルダを新規作成し、既存項目への統合・上書きは行いません。
4. `IsDirectory` が真なら `File` は null です。通常ファイルでは `File.Name` は末尾の名前だけです。同名でも `File` の参照は別です。アプリが選んだ空の書き込みストリームとこの参照で `RdpClipboardDownload` を作成します。0 バイトなら作成時点で `Complete` です。
5. 1 回に 1 件の `RequestNextAsync` を発行し、イベントループで対応する `RdpClipboardFileChunk` を受け取り `AppendAsync` に渡します。短い応答でも受信した分だけ進みます。`Complete` と最終サイズを確認し、必要なら信頼できる SHA-256 と照合し、保存に成功した後だけ出力を利用します。転送中も画面や他のイベントを処理し続けてください。
6. 一覧変更、拒否、タイムアウト、容量不足、取消、切断、ハッシュ不一致では処理を終了します。接続が生きていれば `CancelClipboardFileRequestAsync()` で待機中の範囲を破棄し、転送オブジェクトを破棄します。読み取り中にセッション用トークンを取り消すと接続が終了するため、転送の取消と分けます。再取得した一覧の別項目を、古いハンドルで要求することはできません。

保存先のストリームはアプリが所有します。`RdpClipboardDownload` を破棄しても、ストリームは開いたままで部分出力も残ります。[保存例](../samples/ClipboardFolders/ClipboardStorage.cs)では、固定したルートの下で作成に成功した項目だけを記録し、失敗時にはそのハンドルを使って子から順に削除します。同名衝突時に既存ファイルを消さないよう、名前での削除や再帰削除は行いません。処理途中に名前が見える場合があります。強制終了や後片付けの失敗時は残った出力を隔離してください。

再開を選ぶアプリでは、新たに承認したファイルの参照、利用者が選択した読み書き・シーク可能な部分ストリーム、信頼できる完成ファイルの SHA-256 を `RdpClipboardDownload.ResumeAsync` に渡します。先頭から再計算し、最後の照合に失敗したら出力を破棄します。同じ名前・サイズだけで再開せず、接続の復旧時にも自動再送しません。

## 境界と相互運用

| 対象 | 5.1.0-beta.2 の条件 |
| --- | --- |
| 有効化 | `EnableClipboardFiles` は既定で無効。`ClipboardPolicy.Send` と `Receive` で `Files` を別々に許可。従来の `OfferClipboardFilesAsync` と `RequestClipboardFilesAsync` は階層を拒否 |
| 構成 | フォルダを含め 1～128 件、最上位を 1 として最大 16 階層。親を先に明示し、親名は大文字・小文字を含め同じ綴りで指定 |
| 名前 | 区切りは `\` のみ。UTF-16 で各要素 255 単位、区切り込み・終端を除く全体 259 単位以下。NFC 化と大文字小文字を無視した序数比較で同じ相対名は不可。転送時の綴りは保持 |
| 拒否 | 絶対・UNC・デバイスパス、空要素、`.`、`..`、ADS、末尾のピリオド・空白、予約名、制御文字、方向の強制・分離制御、不正な UTF-16、終端後の非ゼロ、再解析ポイント、デバイス属性 |
| サイズ | 送信は既定で単体 64 MiB、合計 16 MiB。ツリーの合計はストリーム送信・受信とも最大 4,294,967,295 バイト。全量コピーによる送信は合計最大 64 MiB。[方向別の単体・合計上限](clipboard-limits.md)を設定できます。`MaximumTreeBytes` で双方向ともさらに制限可能。通常ファイルには `MaximumFileBytes` と `FileExtensions` も適用。チャンクは既定 64 KiB、最大 1 MiB |
| 表現 | 属性が明示された記述子に限定。フォルダはサイズ 0、通常ファイルは既知サイズ必須。上位サイズ非ゼロ、パスの暗黙補完、ロックを要する転送、4 GiB 以上のファイル、時刻・ACL・属性の保存には非対応 |

[MS-RDPECLIP の能力交換](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/7718c8c9-798d-4788-bb75-64afdc913869)では長い形式名とストリーム転送が必要です。転送元の実パスは開示しません。`FileGroupDescriptorW` と `FileContents` を提示し、一覧では相手の登録 ID を使用します。[ファイル記述子](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/a765d784-2b39-4b88-9faa-88f8666f9c35) は 592 バイトで、名前欄は終端を含む 260 UTF-16 単位です。[範囲要求](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeclip/cbc851d3-4e68-45f4-9292-26872a9209f2)の `lindex` はフォルダを含む元の配列での位置です。ディレクトリへのサイズ・範囲要求は失敗として返します。

[Windows Shell の仮想ファイル形式](https://learn.microsoft.com/en-us/windows/win32/shell/clipboard) と [FreeRDP の Windows 実装](https://github.com/FreeRDP/FreeRDP/blob/master/client/Windows/wf_cliprdr.c) を参照しました。親を先に置く相対名は相互運用上の取り決めです。Windows の全実装が同じ順序、属性、未使用領域のゼロ埋めで送る保証はありません。[実機確認項目](release-5.1.0-beta.2.md)を参照してください。
