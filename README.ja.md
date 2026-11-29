<div align="center">
  <h1>GGEA</h1>
  <p>🌟 SDガンダム ジージェネレーション エターナル アシスタント 🌟</p>
  <p><a href="README.md">简体中文</a> | <a href="README.ja.md">日本語</a></p>
  <p>はじめに：<a href="https://github.com/GundamCC/GGEA-SD-Gundam-G-Generation-Eternal-Assistant/releases/latest">最新版をダウンロード</a>して、<a href="https://www.gundamc.com/ggea/docs/ja/guide/install/">ドキュメント</a>をご覧ください。</p>
  <p><a href="https://www.gundamc.com/ggea/ja/">公式サイト</a> · <a href="CHANGELOG.md">更新履歴</a> · <a href="https://www.gundamc.com/ggea/docs/ja/guide/faq/download/">FAQ</a></p>
</div>
<!-- v1.5.20.1 · 正式发布 / Release -->

## 主な機能

- **デイリータスク**：戦艦の回収、ショップの無料デイリーパック購入、開発・強化各1回、強化育成ステージのスキップ、AP消費、報酬受け取りに対応。ドラッグで実行順序を変更できます。
- **報酬受け取り**：プレゼントとデイリーミッション報酬を受け取ります。設定により、ほかのデイリータスク完了後に最終報酬を受け取れます。
- **AP消費**：メインステージの作品とHARDステージを指定してスキップします。実行順序の変更と設定の保存に対応しています。
- **自動周回**：指定ステージを繰り返しプレイします。周回数や特定の状況での出撃を設定できます。
- **自動スカウト**：スカウト可能なキャラクターを自動でスカウトします。
- **自動攻略**：メインステージ（HARDクリアまで）、ヒストリーステージ（BOSSチャレンジを含む）、強敵襲来、期間限定イベントのメインステージを自動で攻略します。
- **キャラクターリクエスト**：マイベースでキャラクターの依頼を自動で達成します。
- **強敵襲来**：毎日の強敵襲来をスキップします。デイリータスクにも追加できます。
- **期間限定イベント**：イベントステージを毎日10回クリアし、BOSSバトルのスキップとメダルの自動交換を行います。
- **マスターリーグ**：マスターリーグに自動で挑戦します。
- **ボール工場**：指定したGPを獲得するまで、ボールの生産と解体を繰り返します。

## はじめに

### ダウンロード

#### 方法1：GitHub Releases（推奨）

[GitHub Releases](https://github.com/GundamCC/GGEA-SD-Gundam-G-Generation-Eternal-Assistant/releases) から正式版をダウンロードしてください。主リポジトリに正式版がまだない場合は、[旧版の互換ダウンロード](https://github.com/GundamCC/GGEA-Release/releases)を利用してください。ソースの更新と正式パッケージの公開は別です。

#### 方法2：QQグループの共有ファイル

[公式QQグループ：1002150086](https://qm.qq.com/q/zkxGhEiVQQ)

### 使い方

1. ゲームをインストールしたAndroidエミュレーターを起動し、下記のいずれかの横画面設定を選び、ADBデバッグを有効にします。
2. ZIPファイルをすべて展開し、フォルダー内の `GGEA.exe` を起動します。実行ファイルだけを別の場所へ移動しないでください。
3. 右上の設定（「设置」）で、使用するエミュレーターの `adb.exe` を選択します。BlueStacksでは `HD-Adb.exe` を選択してください。
4. 設定でゲームのサーバーと言語を選択して保存します。メイン画面で更新（「刷新」）を押します。検出結果がオンラインのエミュレーター1台だけなら、自動で選択します。複数台の場合は以前選択したオンライン端末を保持し、対象が定まらない場合は手動で選択します。
5. ゲーム内のアカウントと画面を確認してから、必要な機能を選択してタスクを開始します。

VC++ v14 x64 ランタイムは別途必要です。現在のソースでは起動時の検査と `DependencySetup_依赖库安装.bat` の同梱に対応しています。旧パッケージにスクリプトがない場合は [Microsoft](https://aka.ms/vc14/vc_redist.x64.exe) から入手してください。[インストール手順](https://www.gundamc.com/ggea/docs/ja/guide/install/)と実際のリリース内容を確認してください。

## 注意事項

- 推奨エミュレーターはMuMuまたはLDPlayerです。
- 対応サーバー：グローバル版、日本版。
- 対応するゲーム内言語：簡体字中国語、日本語。これはGGEA自体の表示言語とは異なります。
- 動作確認済みのエミュレーター：MuMu 6、MuMu 12、LDPlayer 14、BlueStacks 5。環境によって動作が異なる場合があります。
- 対応OS：Windows 10/11 x64。配布パッケージには.NETランタイムが含まれており、別途インストールする必要はありません。
- 複数のエミュレーターを切り替えて使用できます。
- 自動操作は現在 1280×720（240 DPI）、1600×900（240 DPI）、1920×1080（280 DPI）、2560×1440（320 DPI） の4種類の横画面設定に対応しています。タスク、OCR、デバッグ操作の基準座標は全設定共通で 1920×1080 です。画面認識と入力位置は端末のスクリーンショットサイズに合わせて変換されます。
- AP消費プランは `config/ap_consumption_profiles.json` に保存されます。
- 初回は動作を見守りながら使用してください。ダイヤ消費、課金、認証、想定外の画面が表示された場合は停止して手動で確認してください。

## ダウンロードファイルの確認

Releaseには、ZIPと同名の `.zip.sha256` ファイルも添付されています。以下のファイル名を、ダウンロードしたZIPの名前に置き換えて実行してください。

```powershell
(Get-FileHash -Algorithm SHA256 -LiteralPath '.\<ダウンロードしたZIPのファイル名>').Hash.ToLowerInvariant()
```

出力された値が `.zip.sha256` の先頭列と一致することを確認します。パッケージ内の `build-info.json` にはソースのコミットとファイルのハッシュが記録されています。SHA-256はファイルの整合性確認用であり、電子署名ではありません。

## 使用しているプロジェクト

- [.NET 8](https://dotnet.microsoft.com/en-us/) / [WPF](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/overview/)：WindowsアプリケーションとUI。正式版は自己完結型で配布されます。
- [OpenCvSharp 4.13.0.20260627](https://github.com/shimat/opencvsharp) / [OpenCV 4.13.0](https://opencv.org/)：画像の読み込みとテンプレートマッチング。`OpenCvSharpExtern.dll` はパッケージに同梱されています。
- [ONNX Runtime 1.23.2](https://github.com/microsoft/onnxruntime) / [PaddleOCR PP-OCRv5](https://github.com/PaddlePaddle/PaddleOCR)：ローカルCPUでステージ番号とHARDの見出しを認識します。モデルとライセンスは `resources/common/ocr/` を参照してください。
- [Android Debug Bridge (ADB)](https://developer.android.com/tools/adb)：エミュレーターへの接続、スクリーンショット取得、操作の送信に使用します。ADBは同梱されていません。エミュレーター付属のADBまたはAndroid SDK Platform-Toolsを使用してください。

## 不具合・要望

[Issues](https://github.com/GundamCC/GGEA-SD-Gundam-G-Generation-Eternal-Assistant/issues) に、GGEAのバージョン、Windowsとエミュレーターの環境、再現手順、問題発生前後の操作を記載してください。ログは展開先の `logs/` に保存されます。共有前に個人情報や認証情報が含まれていないか確認してください。

[公式QQグループ：1002150086](https://qm.qq.com/q/zkxGhEiVQQ) でも不具合報告や機能の提案を受け付けています。

## 開発と貢献

[開発ガイド](docs/development.md) · [開発規約](agent.md) · [作業ガイドライン](AGENTS.md) · [プラグイン開発](docs/plugins.md)

## コントリビューターへの謝辞

GGEA に貢献してくださった以下の皆様に感謝します！

<p>
  <a href="https://github.com/periaperia"><img src="docs/contributors/periaperia.svg" width="80" height="80" alt="periaperia" title="periaperia" /></a>
  <a href="https://github.com/Torfaen"><img src="docs/contributors/Torfaen.svg" width="80" height="80" alt="Torfaen" title="Torfaen" /></a>
</p>

## ライセンス

独自コードは [Apache-2.0](LICENSE) で提供します。詳しくは[ライセンスの適用範囲](LICENSE_SCOPE.md)をご覧ください。第三者のコンポーネントとゲーム素材の権利はそれぞれの権利者に帰属します。[第三者ライセンス](resources/common/licenses/NOTICE.txt)と[素材一覧](docs/open-source/assets.md)をご確認ください。本プロジェクトは非公式のコミュニティツールで、ゲームの運営元とは関係ありません。
