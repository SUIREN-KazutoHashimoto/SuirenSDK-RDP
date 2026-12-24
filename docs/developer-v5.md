# 5.0.0 への移行と組み込み

Windows の .NET 10 アプリが対象です。SDK の参照を一つにそろえ、ロックファイルを利用している場合は更新内容をレビューします。公開後に対象プロジェクトで実行してください。

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0]" --source https://api.nuget.org/v3/index.json
dotnet build -c Release
dotnet list package --include-transitive
```

実行中の版は `System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(RdpClient).Assembly)?.InformationalVersion` で確認できます。ビルド情報が付いている場合は `+` より前を比較します。

## 既存アプリの変更点

| 4.0.1 の処理 | 5.0.0 で利用できる情報 |
| --- | --- |
| `RdpException.Error` と `RdpSession.Completion` で分岐 | 引き続き利用できます。障害時は `RdpSession.FailureReport` を優先し、接続中の例外からは `RdpFailureReport.FromException` で取得します。`RdpException.FailureReport` からも参照できます。 |
| ログに例外文を保存 | `report.ToJson()` で構造化された情報を扱えます。詳細履歴は `RdpClientOptions.Diagnostics` と `GetDiagnosticHistory()` で任意に取得します。 |
| クリップボードの一覧とチャンクの `Success` を検査 | `RdpClipboardFileList.FailureCode` と `RdpClipboardFileChunk.FailureCode` を追加。転送失敗時は未完成ファイルの確定をやめ、受信ループは継続します。 |
| 描画方式や UDP の要求値だけを表示 | 実際の合意結果を別に表示します。例えば `channel=Clipboard` の失敗を AVC の失敗として再接続しないでください。 |

β.8 からはパッケージの版を更新します。SDK 本体の C# と公開 API は β.8 と同じです。4.0.1 の公開シグネチャを維持していますが、レコードの新しいプロパティは等価比較やアプリ独自のシリアライズに影響し得ます。旧アプリの DLL 差し替え試験は互換性確認用です。導入時は参照を更新し、アプリを再ビルドしてください。

## 最小の受信例

以下のクラスを .NET 10 プロジェクトに追加します。接続ごとに新しい資格情報をアプリから渡し、例外を再送出した後の UI 方針は呼び出し側が決めます。`showFailure` は例外を投げず、表示だけを行う関数にしてください。受信は 1 セッション 1 ループに限定します。

```csharp
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SuirenSDK.RDP;

public static class DesktopReceiver
{
    public static async Task RunAsync(string host, NetworkCredential credential,
        Func<RdpEvent, Task> onEvent, Action<RdpFailureReport> showFailure,
        CancellationToken cancellationToken)
    {
        var options = new RdpClientOptions
        {
            Width = 1920, Height = 1080, BitsPerPixel = 32,
            KeyboardLayout = 0x0411, EnableDisplayControl = true
        };
        RdpSession? session = null;
        try
        {
            session = await RdpClient.ConnectAsync(host, credential, options,
                cancellationToken: cancellationToken);
            await foreach (var update in session.ReadEventsAsync(cancellationToken))
                await onEvent(update);
        }
        catch (Exception error)
        {
            var report = session?.FailureReport ?? RdpFailureReport.FromException(error);
            if (report != null) showFailure(report);
            throw;
        }
        finally
        {
            if (session != null) await session.DisposeAsync();
        }
    }
}
```

- `onEvent` では `RdpLogonNotification` と `RdpBitmap` を独立に扱います。`RdpDesktopBuffer.Apply` と `RdpViewport` を使う場合は UI スレッドへの切り替えと描画バッファの寿命をアプリで管理します。
- `RdpDisplayControlReady` を受けてから `RequestDesktopResizeAsync` を呼び、リサイズ中の多数の通知は最後の希望寸法にまとめます。`RdpSessionDeactivated` から `RdpSessionReactivated` までは入力を止めます。再開時は `Info` に従い描画バッファと座標変換を更新します。
- ファイルの受信は `EnableClipboardFiles = true` を指定して利用者が選択した場合だけ実行します。`OfferChanged` は一覧の取り直し、`RemoteRejected` は相手の拒否、`EmptyRange` と `RangeLength` は範囲要求の失敗です。未知のコードも失敗として扱います。
- 明示的な切断では `DisconnectAsync` を使用し、最後に `DisposeAsync` を待ちます。入力と受信エラーが重なった場合は最初の障害を優先します。再接続時に以前の入力や資格情報を自動再送しないでください。

[診断情報の管理](diagnostics-v5.md)・[仕様と制約](spec-v5.0.0.md)・[バージョン確認と切り戻し](validation-5.0.md)
