# SuirenSDK-RDP

C# / .NET 10 の UI 非依存 RDP クライアント SDK です。Windows クライアントからの直接 TCP 接続を対象とします。実装中の開発ブランチです。[初版仕様](docs/spec-v0.1.0.md)

## 対応する経路

X.224 → ホスト名と信頼チェーンを検証する TLS → Windows SSPI を使用する NLA/CredSSP → MCS/GCC → ユーザー・I/O チャネルへの参加 → Client Info → Valid Client ライセンス応答 → 能力交換とセッション有効化。サーバーの同期・制御許可・Font Map を確認すると `RdpClient.ConnectAsync` がセッションを返します。Windows ログオンの通知は、その後 `ReadEventAsync` が返す `RdpLogonNotification` で識別できます。

固定単一画面の slow-path RGB565 ビットマップ（非圧縮／Interleaved RLE）を、左上原点・行優先の BGRA32 矩形で返します。入力はスキャンコードの押下・解放、ポインター移動、左右・中央ボタンです。要求する既定値は 1024 × 768、キーボードレイアウトは 00000409 です。幅 200–4096、高さ 200–2160 を指定でき、接続後の寸法は `session.Info` で取得できます。

追加ライセンス交換が必要な RDS 配置、別の色深度、再アクティブ化、描画命令、fast-path、仮想チャネルは初版の対応範囲外です。接続時の能力・画面形式が合わない場合はエラーを返します。

## 実機検証用 CLI

Windows の対話コンソールで、証明書のホスト名に一致する管理下の接続先を指定します。ドメイン、ユーザー名、パスワードは画面に表示しない対話入力で受け取ります。

```powershell
dotnet run --project tools/SuirenSDK.RDP.Cli -c Release -p:EnableSourceControlManagerQueries=false -- --host rdp.example.test --client-name SDK-ALPHA --layout 00000411
```

| オプション | 確認できること |
| --- | --- |
| 既定 | サーバーのログオン通知と最初のビットマップの両方を受信して終了。入力は送信しません。 |
| `--mcs-only` | 両チャネルの参加確認まで進んで終了。ログオンの確認は既定モードで行います。 |
| `--view` | セッションの画面を専用ウィンドウに表示。ウィンドウ内で操作したキーとマウスを送信します。閉じると切断します。 |
| `--port` | TCP ポート。既定は 3389。 |
| `--help` | 接続を開始せず使用法を表示。 |

終了コードは 0 が指定モードの完了、1 が処理失敗、2 が引数または起動環境のエラー、3 がログオン通知・初回ビットマップの観測期限切れ、130 がキャンセルです。接続期限と既定モードの観測期限はそれぞれ 30 秒です。`CredentialsDelegated`、`ChannelsJoined`、`SessionActive`、サーバーのログオン通知を個別に表示します。画面・入力・認証トークンをファイルや診断出力へ記録する機能はありません。

## 検証

```sh
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release -p:EnableSourceControlManagerQueries=false
```

合成ストリームとループバックを使い、TLS の拒否、CredSSP の順序、MCS/GCC の割り当て、有効化、ログオン通知、RGB565 と RLE の復号、入力 PDU、切断を検証します。Windows SSPI による実認証、表示ウィンドウの動作、接続先での入力結果と WTSClientName の照合は実機試験の対象です。
