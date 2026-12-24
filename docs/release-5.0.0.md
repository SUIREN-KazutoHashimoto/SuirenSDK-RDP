# SuirenSDK.RDP 5.0.0

Windows の .NET 10 アプリ向け SDK です。4.0.1 から、接続失敗と予期しない切断の診断、Windows の描画とファイル転送の互換性を改善しました。既存の公開 API と TLS・NLA の接続既定値を維持しています。

**既知の未確認事項：** Classic のウィンドウサイズ変更については合成セッションで修正を確認していますが、実機での再試験は行っておらず、報告された現象の原因・解消は確定していません。最初の画像受信後の `TransportLost` も未解明のまま残ります。Windows ARM64 実機、実ネットワークでの UDP、RDS 環境の検証もこの版では追加していません。詳細は「検証範囲と既知の制約」を参照してください。

- `RdpSession.FailureReport` または `RdpFailureReport.FromException(error)` から最初の障害を JSON にできます。詳細履歴・保存は既定で無効です。自動送信はありません。共有前に、利用者ご自身で JSON に接続先やユーザー名などの機密情報が含まれていないことを確認してください。[共有する項目の選び方](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.0.0/docs/diagnostics-v5.md#共有前の確認)も参照してください。
- Classic の再開時に旧画面の更新を持ち越さないようにし、1 回の更新で扱える矩形数を 512 から 4,096 に増やしました。旧画面の更新が混入せず、512 矩形を超える再描画でも接続が続くことを合成セッションで確認しました。実機で報告された切断が解消したかは未確認です。
- AVC・ClearCodec、動的チャネル、クリップボードファイルの受信にも互換性修正を含みます。
- GitHub Releases に Windows x64・ARM64 の検証 CLI、NuGet パッケージ、SHA256SUMS.txt を用意します。GUI や CLI はライブラリに含みません。

## 導入

nuget.org への反映後、対象のプロジェクトで実行します。

```powershell
dotnet add package SuirenSDK.RDP --version "[5.0.0]" --source https://api.nuget.org/v3/index.json
```

[4.0.1 からの移行](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.0.0/docs/developer-v5.md)・[変更履歴](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.0.0/CHANGELOG.md)・[検証と切り戻し](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.0.0/docs/validation-5.0.md)

## 検証範囲と既知の制約

1920×1080 → 1912×936 → 1172×664 の合成セッションで、休止中の旧画面更新、586 矩形の一括更新、777 矩形の分割更新を確認しました。これらの修正は β.8 と共通です。実機で同じ操作を再試験していないため、報告された現象の原因や解消は確定していません。最初の画像受信後の `TransportLost` は別の未解明の事象です。再発時には機密情報を含まない `receive`、`messageType`、`check`、`reactivationCount`、`firstBitmapDecoded` を確認してください。

Windows ARM64 実機、実ネットワークでの UDP、RDS 環境の検証をこの版で追加していません。機能ごとの利用条件は[実装仕様](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/blob/v5.0.0/docs/spec-v5.0.0.md)に記載しています。性能向上の数値保証はありません。
