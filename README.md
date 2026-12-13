# WindowsSCP

Windows から SCP でファイルを転送する GUI アプリケーションです。

## 機能

- 左にローカル（この PC）、右にリモート（転送先）のフォルダ構成をツリー表示（ファイルも表示）
- 転送方法
  - ファイル／フォルダを選択して **［アップロード ▶］／［◀ ダウンロード］ボタン**
  - ツリーのアイコンを反対側のツリーへ **ドラッグ＆ドロップ**（フォルダ上で少し待つと自動展開）
  - エクスプローラーからリモートツリーへのドロップでもアップロード可能
  - フォルダは中身ごと再帰的に転送
- 認証方式を選択
  - **SSH 鍵ファイル**：`%USERPROFILE%\.ssh` の秘密鍵を自動検出（id_ed25519 / id_ecdsa / id_rsa / .ppk など、パスフレーズ対応）
  - **ID・パスワード**（password / keyboard-interactive 両対応）
- 初回接続時のホスト鍵（SHA256 フィンガープリント）確認、鍵が変わった場合の警告
- 接続履歴の保存（パスワード・パスフレーズは保存しません）
- 右クリックメニュー：更新、新しいフォルダ、削除（ローカルはごみ箱へ）、エクスプローラーで開く
- 転送の進捗表示と中止（現在のファイルの完了後に停止）

## 通信方式

- ファイル転送：**SCP**
- リモートのフォルダ一覧取得：SFTP（SCP には一覧機能がないため）。サーバーで SFTP が無効な場合は `ls` コマンドで取得します。

## インストール

`dist\setup.exe` を実行してください。.NET ランタイム同梱のため、インストール先 PC に事前準備は不要です（Windows 10/11 x64）。
アンインストールは「設定 → アプリ」から行えます。

## ビルド

必要なもの：.NET 8 SDK、Inno Setup 6

```powershell
winget install Microsoft.DotNet.SDK.8
winget install JRSoftware.InnoSetup
powershell -ExecutionPolicy Bypass -File build.ps1 -Version 1.0.0
```

→ `dist\setup.exe` が生成されます。

## ファイル構成

| パス | 内容 |
|---|---|
| `src/WindowsSCP/MainForm.cs` | メイン画面（2 つのツリー、転送ボタン、ドラッグ＆ドロップ） |
| `src/WindowsSCP/ConnectionDialog.cs` | 接続・認証方式の入力ダイアログ |
| `src/WindowsSCP/ScpSession.cs` | SSH 接続、SCP 転送、リモート一覧 |
| `src/WindowsSCP/AppSettings.cs` | 接続履歴・信頼済みホスト鍵の保存（`%APPDATA%\WindowsSCP\settings.json`） |
| `src/WindowsSCP/ShellIcons.cs` | Windows のファイル／フォルダアイコン取得 |
| `installer/setup.iss` | Inno Setup スクリプト |
| `build.ps1` | 発行 ＋ setup.exe 作成 |

使用ライブラリ：[SSH.NET](https://github.com/sshnet/SSH.NET)（MIT License）
