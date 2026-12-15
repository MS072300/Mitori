# Mitori の開発

[English](development.md) | 日本語

使い方は [README](../README.md)。ここはビルド・テスト・中の仕組み・言葉の追加・公開の手順。

## 必要なもの

| もの | 用途 |
|---|---|
| Visual Studio 2026（「Visual Studio 拡張機能の開発」と「C++ によるデスクトップ開発」） | ビルドとデバッグ。.NET 10 の解析サーバーをビルドするため 2026 を使う |
| .NET 10 SDK | 解析サーバー・テスト・Localizer のビルド（`global.json` は 10.0.100 以上） |

LLVM は要らない。clang の組み込みヘッダ（`stddef.h`・`intrin.h` など）は `third_party/clang/21/include` に入れてあり、
ビルドすると解析サーバーの出力の `clang\21` に写る（下の「clang のヘッダの更新」）。

## 構成

```
src/
  Mitori/            VS 拡張機能本体 (.NET Framework 4.8, VS のプロセス内, WPF)
  Mitori.Analyzer/   解析サーバー (.NET 10, 子プロセス, libclang)
  Mitori.Protocol/   両者で共有する型と、言葉の切り替え (netstandard2.0)
tests/
  Mitori.Tests/      解析サーバーの自動テスト (xunit)。Fixtures の C++ を本当に解析する
tools/
  Localizer/         英語の表 (en.json) を作る・確かめる道具
  Update-ClangHeaders.ps1   clang の組み込みヘッダを third_party に写す
third_party/
  clang/             clang の組み込みヘッダと LICENSE.TXT (Apache-2.0 WITH LLVM-exception)
  THIRD-PARTY-NOTICES.txt   VSIX に同梱するライブラリの使用許諾
docs/
  smells-spec.md     「気になる所」の判定の決まり（設計メモ）
```

```
[VS] Mitori.dll ──名前付きパイプ (JSON-RPC)──▶ Mitori.Analyzer.exe ──▶ libclang.dll
      │                                           │
      ├ .vcxproj の設定を読む                      ├ clang-cl として解析
      ├ ツールウィンドウ / 出力ウィンドウ            ├ プロジェクト全体の索引 (%LOCALAPPDATA%\Mitori\Index)
      └ デバッガのイベント                          └ 図・一覧・気になる所を返す
```

### 解析を別プロセスにしている理由

- VS 内の拡張機能は .NET Framework 4.8 で動くが、.NET Framework で使える ClangSharp は libclang 16 まで。
  MSVC の標準ライブラリは Clang 19 以上（VS 2026 では 20 以上）を要求するので、古い libclang では `<vector>` すら読めない。
- libclang がクラッシュしても VS が落ちない。次の呼び出しで解析サーバーを起動し直す。

### 通信が標準入出力ではなく名前付きパイプの理由

.NET Framework が子プロセスの標準入力に書くとき、コンソールの設定によっては先頭に BOM (`EF BB BF`) が付き、
JSON-RPC のヘッダが壊れる（実際に起きた）。パイプは文字コードの影響を受けない。

### 主な設計

| 設計 | 場所 |
|---|---|
| 参照の種類（読み取り・書き込み・読み書き・呼び出し・アドレス取得 など） | `Mitori.Protocol/Symbols/SymbolReference.cs` |
| 描画ライブラリから独立したグラフ構造（図・Mermaid の書き出し） | `Mitori.Protocol/Graphs/GraphModel.cs` |
| デバッガのイベントを 1 か所に集める | `Mitori/Debugging/DebuggerEventHub.cs` |
| 画面・解析の結果の言葉 | `Mitori.Protocol/Localization/Text.cs` |

## ビルドと実行

1. `Mitori.sln` を Visual Studio 2026 で開く
2. スタートアッププロジェクトを `Mitori` にして F5（実験用インスタンスの VS が起動する）
3. 実験用インスタンスで C++ プロジェクトを（ソリューションとして）開き、`.cpp` を開く
4. 「表示 > その他のウィンドウ > Mitori」でツールウィンドウを開く

コマンドでビルドするなら:

```powershell
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" Mitori.sln -restore -p:Configuration=Release -p:DeployExtension=false
```

`src\Mitori\bin\Release\net48\Mitori.vsix` ができる。解析サーバー（`Analyzer\` フォルダ。clang のヘッダも）も中に入っている。

ランタイム入りの版（解析サーバーを .NET 10 ごと入れたもの）は、続けて次を打つ。`Mitori-dotnet-included.vsix` ができる（約 77 MB）。

```powershell
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" src\Mitori\Mitori.csproj -restore -p:Configuration=Release -p:DeployExtension=false -p:MitoriIncludeRuntime=true
```

同じ出力フォルダに作るので、後から作った方が前の `.vsix` を片付ける。両方要るなら、作るたびに別の場所へ写す。

## テスト

```powershell
dotnet test tests/Mitori.Tests
```

- `PitfallCheckerTests`: `Fixtures/Pitfalls/Bugs.cpp`（わざと間違えたコード）で、気になる所の「描画・メモリ・通信」の × と ! が決まった行に出るか。
  `Fixtures/Clean/Clean.cpp`（正しいコード）で何も出ないか。Fixtures は行番号がテストに書いてあるので、改行を変えない（`.gitattributes` で `-text`）。
- `CrtLeakParserTests`・`BufferInspectorTests`: 拡張機能側の読み取り（メモリリークの一覧・バッファの印）を、VS 無しで確かめる（ソースをリンクしている）。
- `TranslationTests`: 英語の表が読めるか、`{0}` の数が合うか、英語に日本語が残っていないか。
- テストの索引は一時フォルダに作る（環境変数 `MITORI_INDEX_DIR`）。

CI（`.github/workflows/build.yml`）は、訳し漏れの確認・テスト・VSIX のビルドを、警告をエラーにして行い、VSIX を成果物に残す。

## 解析サーバーだけを試す

```powershell
src\Mitori.Analyzer\bin\Debug\net10.0\win-x64\Mitori.Analyzer.exe parse path\to\file.cpp /std:c++20 /DUNICODE
```

引数は clang-cl 形式。インクルードパスを省くと、clang がインストール済みの VS を自動で探す。
CLI の表示は日本語だけ（開発用）。中の解析の結果は `MITORI_LANG=en` で英語になる。

| コマンド | すること |
|---|---|
| `parse <file> 引数…` | 解析して、診断と宣言を出す |
| `refs <file> <行> <列> 引数…` | 追跡 |
| `class <file> <行> <列> 引数…` | クラス図 |
| `inspect <file> <行> <列> 引数…` | 仮想関数とメモリ配置 |
| `calls <file> <行> <列> 引数…` | 呼び出しグラフ（Mermaid も出す） |
| `flow <file> <行> <列> 引数…` | フローチャートと複雑度 |
| `includes <file> 引数…` | #include グラフ |
| `states <file> <行> <列> 引数…` | 状態遷移図（Mermaid も出す） |
| `index <フォルダ> <file> <行> <列> 引数…` | フォルダの .cpp で索引を作ってから、追跡・クラス図・詳細欄・仮想関数・呼び出しグラフを全部 |
| `gpu <フォルダ> 引数…` | フォルダの .cpp で索引を作ってから、フォルダの下のシェーダーのバッファと比べる（下の環境変数で、ほかの全体チェックに切り替わる） |

環境変数:

| 変数 | 意味 |
|---|---|
| `MITORI_LANG` | `ja` / `en`。解析の結果の言葉（拡張機能は自分の設定をこれで渡す） |
| `MITORI_INDEX_DIR` | 索引を置くフォルダ（既定は `%LOCALAPPDATA%\Mitori\Index`） |
| `MITORI_CLANG_RESOURCE_DIR` | clang の組み込みヘッダの場所（`...\lib\clang\21`）。同梱のものより先に使う |
| `MITORI_DEPS` | クラス図の依存。0 = 出さない、1 = 中心のクラス、2 = すべて |
| `MITORI_GPU` | `gpu` で行まで出すバッファの名前の一部。`*` なら全部 |
| `MITORI_COM` | 付けると `gpu` の代わりに COM の持ち方を出す |
| `MITORI_PIPE` | 付けると `gpu` の代わりにパイプラインの突き合わせ。値は行まで出す関数名の一部（`*` なら全部） |
| `MITORI_FRAME` | 付けると `gpu` の代わりに毎フレームの重い処理。`*` ならメインループからの道すじも |
| `MITORI_SMELLS` | 付けると `gpu` の代わりに気になる所（フォルダの直下の .vcxproj も読む）。`*` なら理由と根拠も |
| `MITORI_PITDUMP` | 付けると `gpu` の代わりに、描画・メモリ・通信の判定の材料（呼び出し・代入）をそのまま出す。値は呼び出しの名前の一部（`*` なら数だけ） |
| `MITORI_ENUM` | `states` で描く enum の名前の一部 |
| `MITORI_VERBOSE` | 付けると `states` で遷移ごとの場所と文も出す |
| `MITORI_ZIP` | zip のパス。付けると `gpu` の代わりに提出用の zip を作る |
| `MITORI_LISTS` | 付けると `gpu` の代わりに一覧。`*` か `input,collision,imgui,tuning,scene` から選ぶ |
| `MITORI_CHANGES` | `HEAD`・`HEAD~1` など。付けると `gpu` の代わりに変更の図の中身 |
| `MITORI_NAN` | `ファイル\|行\|式`。付けると `gpu` の代わりに NaN の出どころ |
| `MITORI_SEQ` | `ファイル\|行\|列`。シーケンス図（段数は `MITORI_DEPTH`） |
| `MITORI_NS` | `ファイル\|行`。N-S チャート |
| `MITORI_STRUCT` | `*` か始める関数の名前。構造図（段数は `MITORI_DEPTH`） |
| `MITORI_FOLDERS` | `1`・`2`・`3`。末尾に `+` で外のフォルダも。フォルダの依存図 |

CLI の索引は `%LOCALAPPDATA%\Mitori\Index\cli-*.json.gz` に残るので、試し終えたら消してよい。

## 言葉の切り替え

画面・使い方・解析の結果は日本語と英語。日本語の文そのものを鍵にして、英語は `src/Mitori.Protocol/Localization/en.json` に「日本語 → 英語」で置く（gettext と同じ考え）。

### コードの書き方

```csharp
using static Mitori.Localization.Text;

L("調べる")                        // 値を埋め込まない文
F($"{count} 個のファイル")          // 値を埋め込む文。鍵は "{0} 個のファイル"
Paren(name)                        // 補足のかっこ。日本語は（name）、英語は " (name)"
Gap                                // 項目の間。日本語は全角の空白、英語は半角 2 つ
Bullet                             // 行頭の印。日本語は ・、英語は •
string.Join(L("・"), items)         // 区切り。英語では ", "
```

- XAML は `xmlns:l="clr-namespace:Mitori.Infrastructure"` を付けて `Text="{l:T '調べる'}"`。
- 右クリックメニューの文字は vsct の日本語を鍵にして、コマンドを作るときに `Text = L("…")` を入れる（vsct 側に `<CommandFlag>TextChanges</CommandFlag>`）。
- 画面の文字を比べて判定しない（英語では別の文字になる）。種類は enum や bool で持つ。どうしても比べるなら、比べる側も `L("…")` にする。
- 文と文をつなぐとき、英語は前に空白が要る。後ろにつなぐ文の英語は空白で始める。
- `Program.cs`（解析サーバーの CLI）は開発用なので日本語のまま。

### 言葉の決まり方

- 「ツール > オプション > Mitori > General > Language」: Auto（VS の表示言語に合わせる）/ Japanese / English。変えたら VS を起動し直す。
- 拡張機能は起動したときに `Text.Language` を決め、解析サーバーには環境変数 `MITORI_LANG` で渡す。
- 索引には作ったときの言葉を保存していて、言葉が変わると作り直す（索引の中に解析の文が入っているため）。

### 文を足した・変えたとき

```powershell
dotnet run --project tools/Localizer -- extract   # コードの L()・F()・{l:T} を集めて en.json に足す（英語は空）
dotnet run --project tools/Localizer -- check     # 英語の無い文があれば一覧にして失敗する（CI でも動く）
```

`extract` は en.json をコードに出てくる順に並べ直し、使っていない文を一覧にする（消すのは手で）。
空の英語を埋めたら `check` と `dotnet test`（`TranslationTests`）を通す。

古いコードをまとめて包むときは `Localizer rewrite <フォルダ|ファイル>…`（日本語の文字列を `L()`・`F()` で包む）と
`Localizer xaml <ファイル>…`（XAML の日本語を `{l:T}` にする）。どちらも、全角の記号だけの文字列など、包まなかった所を一覧にするので、人が見て決める。

### 言葉を足すなら

1. `en.json` と同じ形で `<言葉>.json` を作る（鍵は日本語のまま）。`Mitori.Protocol.csproj` の EmbeddedResource に足す（LogicalName は `Mitori.Localization.<言葉>.json`）。
2. `Text.Detect` と `Text.Lookup` を、"ja"・"en" の 2 つから表の言葉に広げる。
3. `MitoriOptions` の `MitoriLanguage` に足す。

## clang のヘッダの更新

ClangSharp（libclang）のメジャーバージョンを上げたら、同じメジャーの LLVM を入れてから:

```powershell
winget install LLVM.LLVM
.\tools\Update-ClangHeaders.ps1
```

`third_party/clang/<メジャー>/include` に写り、`VERSION.txt` に版が書かれる。古いメジャーのフォルダは消す。

## 公開の手順

1. `src/Mitori/source.extension.vsixmanifest` の `Version` を上げ、`CHANGELOG.md` に書く。
2. コミットして `main` を push し、CI（`build`）が通ることを確かめる。
3. 同じ版のタグを push する: `git tag v0.1.0`・`git push origin v0.1.0`。
   `.github/workflows/release.yml` が、タグとマニフェストの `Version` が同じか・`CHANGELOG.md` に `## 0.1.0` の節があるかを確かめ、
   翻訳の確認・テスト・Release ビルドをして、`Mitori.vsix`・`Mitori-dotnet-included.vsix` とその版の変更履歴を GitHub の Releases に載せる。
   Marketplace に上げるのはふつうの版（`Mitori.vsix`）だけ（同じ ID の拡張機能は 1 つしか出せない）。
4. Marketplace: `docs/marketplace/publishManifest.json` と `docs/marketplace/overview.md` を使い、
   `VsixPublisher.exe publish -payload Mitori.vsix -publishManifest docs/marketplace/publishManifest.json -personalAccessToken <PAT>`
   （`VsixPublisher.exe` は VS の `VSSDK\VisualStudioIntegration\Tools\Bin` にある。PAT は Azure DevOps で Marketplace の Manage を付けて作る）。
   初めて出す前に、`publishManifest.json` の `publisher` を Marketplace の発行者 ID に書き換え、
   `source.extension.vsixmanifest` の `Publisher` を発行者の表示名と同じにする。

## 「気になる所」の仕様

何を見て判定しているか・何を出さないかは [smells-spec.md](smells-spec.md)（日本語）。
