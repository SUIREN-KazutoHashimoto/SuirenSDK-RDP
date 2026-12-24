# 5.0.0 配布物の確認と切り戻し

## 利用側での確認

1. Windows と .NET 10 を用意します。公開後は [GitHub Releases](https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP/releases/tag/v5.0.0) の ZIP と同じ版の SHA256SUMS.txt を取得します。展開前に `Get-FileHash -Algorithm SHA256 .\SuirenSDK-RDP-v5.0.0-win-x64.zip` などで対象ファイルの値を照合します。
2. 展開先で `.\SuirenSDK.RDP.Cli.exe --version` と `.\SuirenSDK.RDP.Cli.exe --self-test` を実行します。版が 5.0.0 であることを確認してください。後者は接続を行いません。
3. 空の .NET 10 プロジェクトで[導入手順](developer-v5.md)を実行します。パッケージソースを nuget.org のみにし、新しいキャッシュを指定して `dotnet restore --packages .\fresh --no-http-cache --force --source https://api.nuget.org/v3/index.json` で復元します。
4. `fresh\suirensdk.rdp\5.0.0\lib\net10.0\SuirenSDK.RDP.dll` を展開先の SDK DLL と比較します。NuGet がリポジトリ署名を付けるため、GitHub と nuget.org の nupkg 全体のハッシュは異なる場合があります。署名を除く各エントリの内容で比較してください。

## ソースからの確認

.NET 10 SDK を使用し、リポジトリ直下から実行します。実ホストやログオン用の資格情報は不要です。

```powershell
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false
$before = $env:DOTNET_EnableHWIntrinsic
try {
    $env:DOTNET_EnableHWIntrinsic = '0'
    dotnet run --project tests/SuirenSDK.RDP.Tests -c Release --no-build
} finally { $env:DOTNET_EnableHWIntrinsic = $before }
```

Windows x64 の PowerShell 7.3 以降では、新規ディレクトリを指定して `./eng/Build-Alpha.ps1 -Destination "$env:TEMP/rdp-5-review" -ViewerSmoke` を実行できます。旧版の復元には nuget.org と対象の Git 履歴が必要です。ビューアーと WinForms の合成描画、CLI、旧アプリの DLL 差し替え、x64 と ARM64 の apphost、ZIP、nupkg を検査します。x64 上の ARM64 検査はバイナリ構成とマネージド部分が対象です。

## 実機で追加確認する場合

許可された Windows 環境で既定の証明書検証と NLA を維持し、Classic、32 bpp、自動画面サイズで拡大と縮小を繰り返します。各回で休止、再開、最初の画像、入力継続を別々に確認します。再開後の `InvalidMessage` と画像受信後の `TransportLost` は別に記録します。合成試験の結果で個別の実機の原因を断定できません。

## 切り戻し

アプリ側の変更とロックファイルを保存してから更新してください。問題があれば 5.0 固有の API を使う変更も戻し、`dotnet add package SuirenSDK.RDP --version "[4.0.1]" --source https://api.nuget.org/v3/index.json` で固定して再ビルドします。発行済みの同じ版は差し替えられません。利用停止や修正版が必要なときは発行者が影響範囲を確認し、別途判断します。
