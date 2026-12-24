# Classic の再描画と動的解像度変更

v4.0.1 の `src` と開発版の `src` に同じ合成入力を渡し、`RdpSession.ReadEventAsync` の結果を `RdpDesktopBuffer.Apply` で描画しました。
報告済みの進捗から分かるのは、再開後の最初の画像を受信した後に `Unsupported` と `ProtocolError` が出たことまでです。
拒否された更新の種別は記録されていません。以下の試験は、既知の切断原因を一つに確定する証拠にはなりません。

## 比較条件と結果

1920×1080、32 bpp、JIS、Classic で開始し、表示制御の準備完了まで同じ手順を取ります。
クリップボードの準備完了を表示制御の前に挟み、初回描画後にも空の形式一覧を処理します。実際のクリップボードや実ホストは使用しません。信頼性付き UDP の設定値は有効にしていますが、UDP 通信の試験は含みません。

- 固定では変更要求を送らず、同じサイズで描画します。
- 連続変更 A は 1172×664 → 1912×936 → 1920×1080 の順です。
- 連続変更 B は 1912×936 → 1172×664 → 1920×1080 の順です。

各条件で最初に 32 bpp の平面圧縮矩形を表示し、その後の更新を 5 種類、Fast-Path と Slow-Path の 2 通りで比較します。
各テストはフレームの右下で 4 列から 3 列への切り抜き、異なる 2 行の色、アルファ、次の描画、マウス移動、キー押下・解放の送信とセッション継続を確認します。
再有効化時に以前の画像が残っていないことも検査します。

| 最初の描画に続く更新 | 4.0.1 で継続 | 修正後に継続 | 4.0.1 で停止した処理 |
| --- | ---: | ---: | --- |
| 通常の 32 bpp 非圧縮 | 6/6 | 6/6 | なし |
| 24 bpp 非圧縮 | 0/6 | 6/6 | BitmapDepth |
| 24 bpp Interleaved RLE | 0/6 | 6/6 | BitmapDepth |
| 32 bpp 非圧縮、フラグ 0x0400 | 0/6 | 6/6 | BitmapFlags |
| 256 色のパレット通知の後に通常描画 | 3/6 | 6/6 | Slow-Path の GraphicsUpdate |
| 合計 | 9/30 | 30/30 | |

4.0.1 の失敗 21 件はすべて最初の描画後にセッションが閉じ、終了理由が `ProtocolError`、例外が `Unsupported` になりました。
固定でも発生するため、解像度の変更そのものが原因とは判断できません。合成データ上の件数は実利用での発生率を示しません。

## 修正範囲

- 32 bpp デスクトップで 24 bpp 矩形を受け取る場合、矩形の深度で行のパディングや RLE を処理し、不透明な BGRA として反映します。セッションの深度は変えません。
- 圧縮の判定に BITMAP_COMPRESSION を使用します。NO_BITMAP_COMPRESSION_HDR 単独では圧縮として扱いません。未知のビットは拒否します。
- パレット更新は両経路で 256 エントリーと長さを確認します。対応する直接色の描画面にインデックス参照はなく、既存の画素は変えません。
- 追加の確認では、パレットの長さ・色数、未知のフラグ、非対応の色深度で引き続き停止することを検査します。

根拠は [MS-RDPBCGR の矩形形式](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/84a3d4d2-5523-4e49-9a48-33952c559485)、
[パレット形式](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/8cba3676-376e-4088-95f3-bd56e00f24ad)、
[MS-RDPEDISP の再有効化手順](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedisp/bdc90b21-4b14-43bc-9c03-b7fecbfc6a1f) です。

## 再実行

比較用スクリプトは、ローカルの v4.0.1 とコミット済みの HEAD から一時コピーを作ります。外部のパッケージ配信元を使わずにビルドします。30 条件の成否と旧版の停止箇所が表と一致する場合だけ、結果を JSON で表示します。

```sh
python3 -B eng/compare_classic.py
```

開発版だけを確認する場合は復元済みのテストプロジェクトを使います。全体試験にもこの 30 条件を含みます。

```sh
dotnet run --project tests/SuirenSDK.RDP.Tests -c Release --no-restore -p:EnableSourceControlManagerQueries=false -- --classic-repaint
```

旧版の比較には v4.0.1 の別コピーのテスト側だけに `ClassicRepaintTests.cs` と `ClassicRepaintWire.cs` を加え、`SessionTests` を partial にして同じ起動分岐を利用します。比較前に `src` の内容がタグと一致することを確認します。各条件の成否と拒否された処理の分類だけを記録します。

## 未確定事項

元の事象との照合に有用なのは、既存の機密除去済み記録での `FailureCode`、`Receive`、`MessageType`、または SDK が出した定型のエラー分類です。
元の報告だけでは矩形処理やパレット処理に限定できません。実機確認は必須条件から外しています。旧版の個別事象は未確定です。

## 5.0.0 の追加試験

上記 30 条件とは別に、通常の試験一式に `ResizeBitmapTests.cs` を含めています。β.7 で切断された旧画面の先行更新、586 矩形の一括更新、777 矩形の分割更新を縮小時に比較します。β.8 で修正したこれらの合成条件と、画像受信後の `TransportLost` は区別します。実機での再確認は未実施です。
