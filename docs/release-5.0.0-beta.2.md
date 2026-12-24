# SuirenSDK.RDP 5.0.0-beta.2

Windows 向け .NET 10 の RDP クライアント SDK です。GUI は含みません。安定版は 4.0.1 です。

- AVC 444 v2 の選択後、同じ描画面で AVC 444、444 v2、420 の更新を受け取れるようにしました。更新ごとのコーデック ID に合わせて色差データを復号します。
- ClearCodec の最初の層が画像の一部を描き、後続の層が残りを埋める更新を受け付けます。部分描画のまま欠けた画素が残る場合や、画素数が上限を超えた場合は拒否します。
- 障害レポートに AVC の形式判定と ClearCodec の失敗箇所を追加しました。公開 API と TLS・NLA の既定値は変わりません。

β.1 で報告と同じ種類のエラーを合成データで再現し、修正後の描画とセッション継続を確認しました。実機で受信したデータとの一致と、実機での切断解消は未確認です。Classic の動的解像度変更中の通信断も引き続き調査対象です。

### NuGet での導入

nuget.org への反映後、対象プロジェクトで次のコマンドを実行し、アプリを再ビルドしてください。

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0-beta.2]" --source https://api.nuget.org/v3/index.json
```

実行中の SDK は検証 CLI の `--version`、またはアプリが読み込んだ `typeof(RdpClient).Assembly` の `AssemblyInformationalVersionAttribute` で確認できます。例外発生時は `session?.FailureReport ?? RdpFailureReport.FromException(error)` で最初の障害を取得できます。調査時は `ToJson()` の `sdkVersion`、`activeGraphics`、`check`、`command`、`codec` を確認してください。認証情報、画面、通信内容の共有は不要です。
