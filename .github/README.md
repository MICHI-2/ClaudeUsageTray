# ClaudeUsageTray

Claude のサブスクリプションの使用率（5 時間枠・週間制限）を、Windows のタスクトレイに常駐表示するアプリです。

個人が作った非公式のツールで、Anthropic とは関係ありません。使用率の取得には公開仕様になっていない API を使っているため、予告なく動かなくなることがあります。

## できること

- トレイアイコンのリングで、5 時間枠の使用率を表示します。50% で黄、80% で橙、100% で赤に変わります。
- アイコンを左クリックすると、次の内容のポップアップが出ます。
  - 5 時間枠の使用率と、リセットまでの残り時間
  - 週間制限（全モデル・Sonnet・Opus）
  - 直近 10 枠の使用率のグラフ
  - 現在の枠のトークン内訳（入力・出力・キャッシュ作成・キャッシュ読込、モデル別）
- 右クリックのメニューから、Windows 起動時の自動開始を切り替えられます。
- スマホの Claude アプリや claude.ai/code から、この PC の Claude Code に作業を頼めるようにします（v1.1.0 から。初期値はオフ）。

使用率・週間制限・グラフは、Claude Code が表示するものと同じ公式の値です。トークン内訳だけは PC 内の会話ログから数えた値で、公式の使用率とは一致しません。

## ダウンロード

[Releases](https://github.com/MICHI-2/ClaudeUsageTray/releases/latest) から、用途に合うものを 1 つ選びます。

| ファイル | サイズ | 用途 |
|---|---|---|
| `ClaudeUsageTray-Setup.exe` | 約 130 MB | インストーラー。スタートメニューへの登録と自動起動の設定までやります |
| `ClaudeUsageTray-standalone.exe` | 約 65 MB | インストールせずに使う版。ダブルクリックで常駐します |
| `ClaudeUsageTray.exe` | 約 200 KB | .NET 8 デスクトップランタイムが入っている PC 用 |

署名していない exe なので、初回の起動時に「Windows によって PC が保護されました」と出ることがあります。「詳細情報」→「実行」で起動できます。

## 必要なもの

- Windows 10 / 11（x64）
- Claude Code をインストールし、ログイン済みであること
- 自分でビルドする場合は .NET 8 SDK

## 認証情報の扱い

このアプリは、Claude Code が PC に保存しているアクセストークン（`%USERPROFILE%\.claude\.credentials.json`）を読み、`https://api.anthropic.com/api/oauth/usage` への問い合わせにだけ使います。トークンをほかの宛先へ送ったり、ファイルに書き出したりはしません。

Windows 側にファイルが無いときは、WSL のホームも探します。見つからない場合は、右クリックの「Claudeデータの場所を指定…」で `.claude` があるフォルダを選んでください。

## ビルド

本体（.NET 8 ランタイムが入っている PC 用、約 200 KB）:

```
cd ClaudeUsageTray
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist
```

本体（ランタイム内蔵、約 65 MB）:

```
cd ClaudeUsageTray
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o dist-standalone
```

インストーラー（約 130 MB）は、ランタイム内蔵の本体を埋め込んで作ります。先に上の 2 つ目をビルドし、できた exe を `ClaudeSetup\payload\ClaudeUsageTray.exe` に置いてから実行します。

```
cd ClaudeSetup
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o dist
```

## 使い方

`ClaudeUsageTray.exe` を起動すると、タスクトレイに常駐します。終了は、アイコンを右クリックして「終了」です。

インストーラーを使うと、`%LOCALAPPDATA%\Programs\ClaudeUsageTray` に入ります。管理者権限は要りません。アンインストールは、Windows の「設定 → アプリ」からできます。

動作中のデータ（使用率の履歴など）は `%LOCALAPPDATA%\ClaudeUsageTray\` に保存されます。

## スマホからの接続

右クリックの「スマホからの接続」→「接続を受ける」をオンにすると、選んだフォルダで `claude remote-control` を画面なしで動かし続けます。スマホの Claude アプリか claude.ai/code でこの PC を選ぶと、新しい会話を始められます。オンにしておけば、次にアプリが起動したときも自動でつながります。

つながっている会話の数は、ポップアップ・アイコンのツールチップ・右クリックのメニューに「1 / 32」のように出ます（v1.2.0 から）。

スマホで始めた会話は、あとから PC で続けられます。返答が終わったらスマホ側でその会話をアーカイブし、VSCode の Claude Code の履歴から開いてください。

- Windows 版の Claude Code（`claude.exe`）が PATH にあることが必要です。WSL の Claude Code には対応していません。
- 初回だけ、そのフォルダのターミナルで `claude` を実行してフォルダを信頼し、続けて `claude remote-control` を実行して確認に `y` と答えておきます。
- **オンの間は、自分の Claude アカウントから、この PC のファイルの編集やコマンドの実行を頼めます。** 使わないときはオフにしてください。
- 1 つのフォルダで動かせるのは 1 つだけです。ターミナルですでに動かしているときは、空くまで待ちます。
- PC のスリープ中は使えません。アプリを終了すると、スマホから使っている会話も止まります。

## ファイル

| パス | 中身 |
|---|---|
| `ClaudeUsageTray/Program.cs` | アプリ本体（C# / .NET 8 WinForms） |
| `ClaudeUsageTray/RemoteControl.cs` | スマホからの接続 |
| `ClaudeSetup/Program.cs` | インストーラー |

## 版

タグ `vX.Y.Z` で区切ります。X は作りの大きな変更、Y は機能の追加、Z は不具合の修正と文書です。

## ライセンス

MIT License（[LICENSE](../LICENSE)）
