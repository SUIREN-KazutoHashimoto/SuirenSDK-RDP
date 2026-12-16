# SuirenSDK-RDP
C#製のRDPクライアントSDKを開発中です。[初版仕様](docs/spec-v0.1.0.md)。

現在は接続交渉フレームと、証明書を検証するTLS転送、CredSSPの内部クライアント処理まで。WindowsのSSPIを使う認証経路を追加し、サーバー鍵の照合後にのみ資格情報を暗号化して送る順序を合成データで検証しています。Windows接続先での認証は未検証。セッション、画面、入力は未実装です。
この段階をAlphaリリースや接続可能なクライアントとして扱いません。

.NET 10 でオフラインの合成データテストを実行する:

```sh
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release
```
