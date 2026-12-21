# SuirenSDK.RDP 5.0.0-beta.3

Windows 向け .NET 10 の RDP クライアント SDK です。GUI は含みません。安定版は 4.0.1 です。

- ClearCodec でキャッシュ済みのグリフを、画素数が同じで縦横の異なる領域にも描けるようにしました。画素の並びを維持し、画素数が違う参照は拒否します。障害レポートの `check` でインデックス、面積、未登録、画素数の不一致を区別できます。
- サーバーが選んだ描画機能を反映します。例えば、バージョン 10 の応答で AVC が無効な場合は Progressive へ移行します。提示していないバージョンは受け付けません。
- 描画用ビットマップキャッシュは選択されたフラグに従います。THINCLIENT または SMALL_CACHE なら最大 4,096 枠・16 MiB、それ以外は最大 25,600 枠・100 MiB です。必要な分だけ確保するため、大きいキャッシュを使う接続ではメモリ使用量が増える場合があります。
- ClearCodec の帯の高さを仕様上限の 52 画素までに制限しました。短い縦列の再配置、全高の縦列の参照、リセット後の再利用を検証しました。

公開 API、TLS 証明書検証、NLA の既定値に変更はありません。β.2 で拒否された描画パターンを合成データで再現し、修正後の画素とキャッシュの境界を確認しました。実機での切断の原因が同一か、実際に解消したかは未確認です。Classic の動的解像度変更後の切断も引き続き調査対象です。

### NuGet での導入

nuget.org への反映後、対象プロジェクトで次のコマンドを実行し、アプリを再ビルドしてください。

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0-beta.3]" --source https://api.nuget.org/v3/index.json
```

実行中の版は検証 CLI の `--version`、または `typeof(RdpClient).Assembly` の `AssemblyInformationalVersionAttribute` で確認できます。切断時は `session?.FailureReport ?? RdpFailureReport.FromException(error)` から `ToJson()` で取得した `sdkVersion`、`activeGraphics`、`check`、`command`、`codec` を確認してください。認証情報、画面、通信内容は共有しないでください。

### 参照した MS-RDPEGFX の仕様

[グリフ再利用の例](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpegfx/d16e42b5-30f6-4806-a00b-fa292655add6)・[帯の高さ](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpegfx/e6f05a9f-0753-4fad-ab47-c01e2f316379)・[描画機能の選択](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpegfx/31c6e2b1-335b-4a75-9454-bb2309958c21)・[ビットマップキャッシュ](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpegfx/d1c1540f-9bc7-4344-81e0-3cce6b845f86)
