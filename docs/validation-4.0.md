# SuirenSDK.RDP 4.0 の導入と動作確認

対象は Windows の .NET 10 アプリです。NuGet パッケージは GUI に依存しない SDK のみです。画面を表示して試す場合は、Release から CPU に合う検証用 ZIP を選んでください。

## 既存のアプリを移行する

1. 現在のプロジェクトとロックファイルを保存します。既存の 3.x からはパッケージ名と名前空間をそのまま使用します。下記のコマンドは利用側のプロジェクトで実行します。
2. 最初は既存の接続オプションでビルドしてください。既定値はクラシック描画、単一画面、16 bpp です。転送を許可する機器とデータはアプリで選びます。
3. 既存のイベント処理を確認します。1 接続につき受信ループは 1 本です。処理しないイベントは読み飛ばし、追加の列挙値を許容してください。再接続後は古いイベントやハンドルを使い回さず、統計の基準値も取り直します。
4. 問題が起きた場合は接続を閉じ、以前の参照とロックファイルを一緒に戻して復元します。SDK は接続プロファイルや証明書ストアを自動で変更しません。

```powershell
$version = '4.0.1-preview.1'
dotnet add package SuirenSDK.RDP --version $version --source https://api.nuget.org/v3/index.json
dotnet build -c Release
```

バージョンを固定する場合はプロジェクト内の参照に `Version="[4.0.1-preview.1]"` と指定します。nuget.org からの取得に GitHub のトークンは不要です。GitHub Packages を使う場合の認証は別です。

## 機能を選ぶ

| 目的 | アプリから使う機能 | 動作確認の要点 |
| --- | --- | --- |
| 接続設定の共有 | `RdpProfile.Load`、`ToOptions()` | 読み込み後に利用者が接続先を照合します。署名付き .rdp の署名検証、保存済みパスワードの取り込みは行いません。 |
| 接続条件の固定 | `RdpConnectionPolicy`、`ConnectAuthorizedAsync` | ホスト名とポートは完全一致です。資格情報を求める前に TLS・Kerberos と許可する転送の条件を確認します。 |
| 複数接続・通信復旧 | `RdpSessionManager`、`OpenBatchAsync`、`RecoverAsync` | 登録上限とタイムアウトを設定します。開いた接続ごとに受信します。元のデスクトップへの復帰はサーバーに依存します。 |
| 描画負荷の調整 | `ConnectionQuality`、`RdpPaintQueue`、`RdpGpuSurface` | 取得できない通信統計は null です。GPU への転送に失敗した場合は CPU 上の BGRA32 を使用できます。 |
| 複数画面・入力 | `RdpDisplays.Select`、`RdpPointerTracker`、`RdpImeComposition`、`SendPenAsync` | 画面サイズの確定通知を待ちます。ペン・タッチは許可後に `RdpTouchReady` を待ちます。閲覧専用時は入力を送れません。 |
| ファイル送受信 | `RdpClipboardPolicy`、`RdpClipboardDownload` | 形式と方向を個別に許可します。既知の SHA-256 がある場合は全体の照合後にのみ保存物を確定します。相手から届いた名前をパスに使わないでください。 |
| 仮想機器・音声 | `RdpDeviceDispatcher`、`RdpPcmConverter`、`RdpAudioPlayout` | 実際の機器を選ぶのはアプリです。音声は PCM16 です。再生済みの応答には受け取った元のブロックを使います。 |
| ゲートウェイと RDS | `RdpGatewayOptions`、`RemoteWindows` | ゲートウェイと接続先の TLS は個別に検証します。RemoteApp は公開済みの別名 1 件が対象です。 |
| アプリ固有の通信 | `RdpApplicationChannels` | サーバー側にも対応実装が必要です。登録済みの名前に限りサーバー側から開設できます。 |
| 記録・診断 | `RdpScreenCapture`、`RdpFrameRecorder`、`RdpDiagnostics` | 記録は明示的な同意を取得し、画像の保存先を保護します。診断には段階名と集計値を使い、資格情報や画面内容を記録しません。 |

## 接続せずに描画を試す

次のコードは人工の 1 ピクセルを既存の描画コールバックに渡します。画像はコールバックの実行中だけ借り、あとで使用する場合はコピーします。

```csharp
using SuirenSDK.RDP;

var mock = new RdpMockSession(new(800, 600, 32),
    new RdpMockStep(TimeSpan.Zero, new RdpBitmap(0, 0, 1, 1, new byte[] { 0, 0, 255, 255 })));
await mock.PresentAsync((frame, token) =>
{
    Console.WriteLine(frame.DirtyRegion);
    return ValueTask.FromResult(true);
});
```

## ZIP を確認する

Release の `SHA256SUMS.txt` と ZIP を同じフォルダーに保存します。PowerShell で次を実行します。ARM64 の場合は `win-arm64` に変更します。ZIP は .NET 10 ランタイムが必要です。nuget.org の署名後にはパッケージ全体のバイト列が変わることがあります。配布工程では署名前の nupkg と復元後の SDK DLL を別々に照合します。

```powershell
$version = '4.0.1-preview.1'
$rid = 'win-x64'
$file = "SuirenSDK-RDP-v$version-$rid.zip"
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash.ToLowerInvariant()
if ((Get-Content -LiteralPath .\SHA256SUMS.txt) -cnotcontains "$hash  $file") { throw 'ZIP checksum mismatch' }
$dest = Join-Path $env:TEMP ([guid]::NewGuid().ToString())
Expand-Archive -LiteralPath $file -DestinationPath $dest
$cli = Join-Path $dest 'SuirenSDK.RDP.Cli.exe'
if ((& $cli --version) -cne "SuirenSDK.RDP $version") { throw 'Version mismatch' }
& $cli --self-test
if ($LASTEXITCODE -ne 0) { throw 'Offline test failed' }
```

## 実機で確認する場合

許可済みの検証環境で、証明書の名前と一致する FQDN に置き換えます。秘密は引数やログに入れません。最初のコマンドは TLS 検証で終了します。次は入力を無効にした表示、最後は通常の入力の試験です。前の接続を閉じてから次に進みます。

```powershell
& $cli --host desktop.example.org --check-tls --debug
& $cli --host desktop.example.org --strict-tls --view --view-only --debug
& $cli --host desktop.example.org --strict-tls --view --client-name SDK-TEST --layout 00000411 --debug
```

資格情報の送信やセッション確立だけでログオン成功とは判定しません。接続先のデスクトップ、キーボード・マウス、接続先 PowerShell の `$env:CLIENTNAME` が `SDK-TEST` になることを確認します。

## 自動表示と UDP の切り分け

- `NlaSelected` の次が `TlsValidation` の場合、最初の TCP 経路の TLS 検証で止まっています。`ReliableUdpConnecting` より前には追加 UDP 経路の検証は始まっていません。
- `RemoteCertificateNameMismatch` は名前の不一致、`UntrustedRoot` は発行元を信頼できない状態です。この組み合わせだけでは自己署名かどうかは確定しません。信頼できる発行元と証明書に一致する名前を確認してください。
- 対話モードでの自己署名確認には、接続用の `RdpClientOptions.OnSelfSignedCertificate` にアプリの確認処理を設定します。UDP を切り替える場合は `options with { EnableReliableUdp = useUdp }` のように既存の設定を保持します。`ProbeTlsAsync` は厳格な検証専用です。これを対話モードの必須条件にすると、確認処理より先に接続が終了します。
- 接続操作は非同期で待ちます。アプリの確認処理は UI スレッドで表示し、キャンセルと制限時間を尊重してください。ホストと証明書の名前、不一致の有無、有効期限、指紋を表示します。別の信頼できる経路で照合し、利用者が明示的に選んだ 1 回だけ続行します。署名の検証ができない証明書や期限切れの証明書は対象外です。追加 UDP 経路では標準 TLS 検証に合格し、同じ証明書が提示される必要があります。確立できなければ TCP 経路を維持します。
- `CertificatePrompt=Strict` は対話なし、`SelfSignedNotConfigured` は自己署名用コールバック未設定、`RevocationNotConfigured` は失効情報取得不能時のコールバック未設定、`Ineligible` は確認条件外、`HandlerFailed` は確認処理の例外です。引数、ユーザー名、秘密、画像、証明書の情報をログに含めないでください。
- `FastPathOutputAdvertised` の後の失敗は `Activation`、`Check`、`PduType` で判別します。3.6.0 以降は MS-RDPBCGR 2.2.12.1 で規定される送信元 ID 0 のモニター配置通知に対応します。自動表示に近い条件は CLI の `--view --fit-window --debug`、動的リサイズなしの条件は `--view --debug` で確認できます。

## セッション開始後の描画を切り分ける

`FirstFastPathPdu` は最初に受信した FastPath パケットを示します。直後のエラーが同じパケットに起因するかは、この通知だけでは判断できません。

- `InvalidMessage` に `Receive=FastPath` が付く場合は更新種別 `Type`、`Receive=Graphics` が付く場合は `Check` と、出力されていれば `Command`、`Codec` を記録します。例外を表示するアプリでは `RdpException.Error` と SDK が生成した `RdpException.Message` を確認してください。受信バイト列や画像は不要です。
- `Check=ZGFX` はグラフィックスの展開、`Surface` は描画領域の操作、`AvcRegions` は AVC の更新領域、`H264` は符号化された画像のヘッダーを検査する段階です。
- 解像度と接続方法を固定し、描画だけを Classic にして比較できます。3.9.0 以降は、プログレッシブ 4:2:0 の 1920×1080 を 1920×1088 で符号化する場合など、右端と下端の最終マクロブロック内の余白を許容します。

仮想チャネルの受信では Receive=VirtualChannel の後の Check、Size、Limit、Total、Flags を確認します。描画方式の確定で Check=Capabilities が出た場合は Version と Flags が診断に使えます。

ClearCodec の NSCodec サブコーデックを追加しました。メインの MCS メッセージチャネルでは、接続中の RTT・帯域測定とハートビートを追加トランスポートの要求と分けて処理します。UDP 確立に失敗した場合も TCP でこれらのメッセージを処理できます。実機での再確認は未完了です。

## Progressive の途中で切断されたとき

`Receive=Graphics`、`Command=2`、`Codec=9` の組み合わせ は RemoteFX Progressive の画像更新を指します。選択した描画モードと実際に受信する個々のコーデックが異なる場合もあります。次の表は `Check` の主な値です。

| 値 | SDK が処理していた内容 |
| --- | --- |
| `ProgressiveFrame`、`ProgressiveBlock` | フレームの順序、ブロックの長さ |
| `ProgressiveRegion`、`ProgressiveRectangle`、`ProgressiveTile` | 領域のサイズ、矩形の境界、タイルのヘッダー |
| `ProgressiveDifference`、`ProgressiveUpgradeContext` | 差分の基準、画質を上げるための状態 |
| `ProgressiveQuantizer`、`ProgressivePrecision` | 量子化テーブル、前回からのビット数の差 |
| `ProgressiveRlgr`、`ProgressiveSrl`、`ProgressiveRaw` | 初回または差分の復号、画質向上時のランレングス符号または生ビットの復号 |

実行中の SDK 版は次のコードで確認できます。`Graphics pipeline ready` のバージョンは描画プロトコルの番号です。描画コマンドのヘッダーが途中で切れている場合など、復号処理に入る前は `Check=Command` と表示されることがあります。

```csharp
using System.Reflection;
using SuirenSDK.RDP;

var sdk = typeof(RdpSession).Assembly;
var version = sdk.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? sdk.GetName().Version?.ToString();
Console.WriteLine($"SuirenSDK.RDP {version}");
```

受信エラーが起きると、受信側が呼び出し元に例外を返す前にセッションが閉じます。終了時には入力の受付を止めてください。送信前に `session.IsActive` を確認し、確認後に終了した場合に備えて送信時の `ObjectDisposedException` は `session.IsClosed` かつ `ObjectName == nameof(RdpSession)` の場合だけ終了処理として扱います。受信側の例外と `session.Completion` の終了理由は別途確認します。

アプリから問い合わせる際は、実際に読み込んだ SDK のバージョンと `Receive`、`Check`、`Command`、`Codec` を控えてください。ユーザー名、接続先、画像、受信データは不要です。切り分けのため、同じ表示サイズで Classic に切り替えて新しい接続を試せます。

## 検証の範囲

- Windows Server 2022 と 2025 の CI は合成通信・ループバック・描画用ウィンドウ、配布パッケージと旧版を使った互換性検査を分担します。ARM64 の検証はクロスビルド、起動ファイルの形式、共通 DLL の一致までです。
- 過去に 2.0.0-rc.1 で実機の基本操作を確認しました。4.0 系の実機ログオン、RDS、RD Gateway、UDP、デバイス、実際の GPU、複数画面、音声、タッチ、ARM64 の動作は未確認です。
- 完全なゼロコピーの描画、汎用 USB、物理ドライブ全体の共有、フォルダー単位の転送、Easy Print、動画リダイレクト、圧縮音声は含みません。記録形式は無圧縮の画像列です。SHA-256 の一致で発行元の身元までは証明できません。
- 合成連続試験とベンチマークは障害の再発を検出するための短時間の試験です。長期稼働や実機の応答速度を保証しません。

```powershell
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false -- --soak-minutes 2
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false -- --benchmark
```
