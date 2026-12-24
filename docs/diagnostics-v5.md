# 5.0.0 の障害レポートとローカル履歴

## 最小クライアント

検証用 CLI の `--self-test` は接続を行いません。障害レポートの出力は `--failure-report`、直近の処理履歴を含む出力は `--diagnostics` です。同時には指定できません。どちらもファイルに保存せず、自動送信しません。
診断自体の確認にはローカルの合成テストを使います。実ホストへの接続は 5.0.0 の検査条件に含めません。

## GUI 利用側の最小変更

接続中や受信中に例外が発生したときは、セッションがあれば session.FailureReport、
接続前の失敗時は RdpFailureReport.FromException(error) から取得します。
下記の session は接続試行ごとに初期化した RdpSession? です。

```csharp
var report = session?.FailureReport ?? RdpFailureReport.FromException(error);
if (report != null)
{
    string json = report.ToJson();
    // アプリの詳細画面に表示し、共有は利用者が選択した場合のみ行う。
}
```

既存の例外処理と Completion はそのまま利用できます。最初の終了原因を保持し、送信と終了が競合したときは
session.FailureReport を優先します。通常のキャンセル・ローカル終了・サーバーのログオフではレポートはありません。
未確認の項目は null です。lastStage は最後に観測された進捗、operation は失敗した処理です。
requestedGraphics と activeGraphics、reliableUdpRequested と reliableUdpEstablished は区別します。

調査履歴の有効化は options with { Diagnostics = new RdpDiagnosticOptions { Enabled = true } } で行います。
GetDiagnosticHistory() は接続中の直近最大 2,048 イベントを返します。古い履歴の破棄数は droppedEvents です。
入力内容、画像、パケット、証明書、ユーザー識別子、例外の自由文は出力しません。SDK による送信はありません。
RdpFrameRecorder とは独立しており、診断で録画は始まりません。

Windows で障害レポートをローカル保存するときだけ、さらに SaveLocally = true を指定します。
ローカル固定ドライブの %LOCALAPPDATA%\SuirenSDK.RDP\Diagnostics に failure-0.jsonl から failure-4.jsonl を保存します。
最大5ファイル、各5 MiB。保持の目安は24時間で、保存を有効にした起動時・書き込み時・実行中の15分ごとに期限切れを削除します。
アプリの停止中は削除できないため、次回の確認まで残ります。不要になったら上記ファイルを削除できます。
処理待ちが8件を超える場合や保存先が利用できない場合は保存を諦めます。終了直前の書き込みも保証されません。
アプリが保存・転送するコピーはアプリで管理してください。

## 判定例

| 観測された値 | 最初に見る点 |
| --- | --- |
| `receive=FastPath`、`messageType=1` | ビットマップ更新です。`check` が BitmapBounds なら再開後の寸法、BitmapCount なら矩形数またはヘッダー領域、BitmapPlanar なら 32 bpp の圧縮形式を確認します。 |
| `receive=VirtualChannel`、`channel=Clipboard` | 転送を中止し、一覧・チャンクの失敗イベントとセッション障害を区別します。 |
| `disconnectReason=TransportLost` | 受信段階とサーバー通知の有無を確認します。`reliableUdpRequested=true` だけでは UDP の確立を意味しません。 |

## 共有前の確認

`FailureReport` の JSON を共有する前に、利用者ご自身で送信する内容を読み、接続先のホスト名や IP アドレス、ユーザー名、資格情報などの機密情報が含まれていないことを確認してください。アプリが付け加えた情報も確認し、調査に必要な項目だけを共有してください。

障害を共有するときは `sdkVersion`、`operation`、`error`、`receive`、`messageType`、`check` と、必要に応じて `reactivationCount`、`firstBitmapDecoded` を選びます。相関 ID は同じ接続試行を識別するための値です。例外全文やアプリが別に記録したホスト名、ユーザー名、画面、入力、ファイル名は添付しないでください。
