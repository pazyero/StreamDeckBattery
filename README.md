# Battery Deck

Stream Deck用のWindowsプラグインです。Razer Naga V2 ProまたはINZONE Budsのバッテリー残量をキーにパーセンテージで表示します。

## 対応

- INZONE BudsのUSB 2.4GHzドングルからHID経由で残量を取得します。
- INZONE Hubと同時に使用できます。INZONE Hubを終了する必要はありません。
- Razer Naga V2 ProはRazer Synapse 4のローカルログから残量を取得します。HIDへの問い合わせやSynapseの起動設定変更は行いません。
- 30秒ごとに残量を更新し、キー押下でも再取得します。
- 左、右、ケース、左右の低い方を選べます。
- 100～80%、79～60%、59～40%、39～20%、19～0%の各範囲に画像を設定できます。
- キー押下時に指定したコマンドをWindowsの`cmd.exe`で実行できます。ユーザー作成プロファイルへの切替にはStream Deck標準の「プロファイル切替」アクションを使用します。
- 表示するデバイスをアクションごとに設定できます。バッテリー残量はStream Deck標準のタイトルとして表示し、タイトル文字列はプラグインが管理します。位置とサイズはStream Deckのタイトル設定で調整します。
- デバイス、画像、コマンドなどの設定は、Stream Deckのアクション設定として保存・復元します。

ケースの残量は、イヤホンがケースに戻ったときにドングルへ中継されたスナップショットです。ケースが充電中かどうかはデバイスから通知されないため表示しません。イヤホンがケース内にあるなど、デバイスが応答しない場合は`--`を表示します。

## ビルドとインストール

必要環境: Windows 10以降、.NET 10 SDK。

Stream Deckを完全終了してから、`build-and-install.bat`を実行してください。ビルドとStream Deckプラグインフォルダーへの配置を一括で行います。

完了後にStream Deckを起動し、アクション一覧の「Battery」カテゴリーから「Battery」をキーに配置してください。配置先は`%APPDATA%\Elgato\StreamDeck\Plugins`です。

## テスト

Synapseログのレコード解析テストは次のコマンドで実行できます。

```powershell
dotnet test .\tests\BatteryDeck.Tests\BatteryDeck.Tests.csproj
```

このテストはログ解析を対象とし、HID機器やStream Deckとの実機連携は対象外です。

## アイコンの設定

キーのプロパティインスペクターでデバイスを選択し、残量範囲の「icon選択」ボタンから5種類の画像を設定します。Windowsの画像選択ダイアログからStream DeckのICON LibraryにあるPNG画像も指定できます。選んだ画像は144×144 PNGに変換してアクション設定に保存されます。パーセンテージはStream Deck標準のタイトルとして表示され、位置・サイズはStream Deckのタイトル設定から変更できます。

## キー押下時の動作

「キー押下時に実行するcmd」にコマンドを入力します。`shell:startup`など`shell:`で始まる場所はExplorerで開きます。cmdがエラー終了した場合はログに終了コードを記録し、キーにエラーを表示します。

ユーザー作成プロファイルへの切替は、Stream Deck SDKの制限によりプラグインからは実行できません。プロファイルを切り替えるには、Stream Deck標準の「プロファイル切替」アクションを別キーに配置してください。

Razer Naga V2 Proの残量取得は、Synapseの`background-manager`ログに記録される`connectedDevices`の`powerStatus.level`を読み取ります。ログ形式はSynapseの内部実装に依存するため、Synapseの更新で変更される可能性があります。

INZONE Budsの応答しないケースについては、イヤホンがケース内にあるとドングルが問い合わせに応答しない場合があります。HID collectionの選択条件と応答位置は、公開されている[INZONE Buds Battery Trayのプロトコル資料](https://github.com/takamachi66/inzone-buds-battery-tray/blob/main/docs/protocol.md)を参考に独立して実装しています。
