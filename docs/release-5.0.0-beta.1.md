# SuirenSDK.RDP 5.0.0-beta.1

Windows 用 .NET 10 のテスト版です。GUI は含みません。通常の接続設定、TLS 証明書検証と NLA の既定値は従来どおりです。安定版を使う場合は 4.0.1 を指定してください。

## 更新内容と確認範囲

- 接続に失敗したときやセッションが予期せず終了したときに、SDK から最初の障害を JSON で取り出せます。通常のキャンセルやローカルからの切断は障害として記録しません。
- 詳細な履歴とローカル保存は個別に有効化できます。自動送信は行いません。
- Classic の 32 bpp 画面で 24 bpp 矩形を描画できるようにし、圧縮の判定とパレット更新処理を修正しました。
- 1920×1080 の固定表示と、1172×664、1912×936、1920×1080 の間の連続変更を合成データで比較しました。再開後の最初の画像に続く更新で、従来は固定表示でも同じ種類の切断が起きました。元の報告には拒否された更新の種別がなく、同じ原因かは未確定です。
- この版では実ホストへの接続、Windows 上でのウィンドウ操作、実際の UDP 通信は未確認です。実環境での切断解消や性能向上は保証していません。

## 手元のパッケージを利用する

取得した nupkg を専用の空フォルダーに置き、PowerShell から対象の .NET 10 プロジェクトのディレクトリで実行します。下の例ではそのフォルダーをプロジェクト直下の `local-feed` とします。

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0-beta.1]" --no-restore
dotnet restore --source .\local-feed --packages .\.rdp-beta-cache --no-http-cache
dotnet build --no-restore
dotnet list package --no-restore
```

上記は SDK だけを参照する場合の手順です。既存 GUI にほかの依存パッケージがある場合は、復元時の `--source .\local-feed` を `"-p:RestoreAdditionalProjectSources=$PWD\local-feed"` に置き換え、既存の配信元を維持してください。パッケージソースマッピングを使用している場合はローカル配信元に `SuirenSDK.RDP` を割り当ててください。ローカル検証用キャッシュは公開後の検証に流用しないでください。

## アプリが実際に読み込んだ SDK の確認

```csharp
using System.Reflection;
using SuirenSDK.RDP;

var version = typeof(RdpClient).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
Console.WriteLine(version);
```

先頭が `5.0.0-beta.1` であることを確認してください。描画プロトコルの番号と SDK の版は別々です。

## 障害レポートの取得

接続試行ごとに `RdpSession? session = null;` から始め、接続時と受信時の例外処理で次のように取得します。終了時は `session.Completion` が完了した時点でも `session.FailureReport` を参照できます。

```csharp
var report = session?.FailureReport ?? RdpFailureReport.FromException(error);
if (report is not null)
{
    var json = report.ToJson();
    // 利用者が内容を確認して共有を選べる詳細画面に表示します。
}
```

既定で利用できます。取得できなかった項目は null です。Classic の調査では `sdkVersion`、`correlationId`、`operation`、`failureCode`、`receive`、`messageType`、`reactivationCount`、`firstBitmapDecoded`、`sinceReactivationMs` が役立ちます。接続先、アカウント名、資格情報、スクリーンショットは共有不要です。例外全文や GUI のログ全文を添付しないでください。

詳細な履歴が必要な場合だけ、接続前に次を設定します。

```csharp
options = options with { Diagnostics = new RdpDiagnosticOptions { Enabled = true } };
```

直近最大 2,048 件の処理種別や経過時間を保持します。資格情報、認証トークン、画面、キー入力、クリップボードやファイル内容、生パケットは記録しません。Windows でローカル保存も必要なら `SaveLocally = true` を追加します。保存先は `%LOCALAPPDATA%\SuirenSDK.RDP\Diagnostics` です。最大 5 ファイル、各 5 MiB、保持の目安は 24 時間です。期限切れの検査は保存機能の開始時、書き込み時、動作中の 15 分ごとに行います。停止中は次回まで残る場合があります。処理待ちが多い場合や書き込み失敗時はファイルが残らないことがあります。

## 同梱の動作確認用 CLI

展開先にある CLI のフォルダーで次を実行できます。Windows 用 .NET 10 ランタイムが必要です。いずれも外部への接続やログオンを行いません。

```powershell
dotnet .\SuirenSDK.RDP.Cli.dll --version
dotnet .\SuirenSDK.RDP.Cli.dll --self-test
dotnet .\SuirenSDK.RDP.Cli.dll --help
```

通常の接続時は、失敗時の JSON だけを追加する `--failure-report` と、セッション用の履歴も付ける `--diagnostics` のどちらかを選べます。出力は標準エラーです。認証情報をコマンド引数に指定しないでください。
