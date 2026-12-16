# SuirenSDK-RDP
C#製のRDPクライアントSDKを開発中です。[初版仕様](docs/spec-v0.1.0.md)。

現在は接続交渉フレームと、証明書を検証するTLS転送、CredSSPのフレーム・TSRequest・鍵バインディングのハッシュ計算まで。SPNEGOの接続や資格情報の送信はまだ行いません。CredSSPによるユーザー認証、セッション、画面、入力は未実装です。
この段階をAlphaリリースや接続可能なクライアントとして扱いません。

.NET 10 でオフラインの合成データテストを実行する:

```sh
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release
```
