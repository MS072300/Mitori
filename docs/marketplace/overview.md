# Mitori

[日本語の説明は下にあります](#日本語)

A Visual Studio extension for C++, especially DirectX 12 games. It turns code into diagrams and lists, makes values easier to see when the debugger stops, and finds issues before you submit your project. **It never rewrites your code**, and all analysis runs locally; your code is never sent anywhere.

<!-- IMAGE: demo.en.gif — see docs/images/README.md. Remove this comment and the one below once the file exists.
![Put the cursor on a class, press Class diagram, double-click a box to jump to the code](https://raw.githubusercontent.com/MS072300/Mitori/main/docs/images/demo.en.gif)
-->

- Visual Studio 2022 (17.x) / 2026 (18.x), x64, Community, Professional and Enterprise
- English and Japanese UI (Tools > Options > Mitori > General)
- No LLVM installation needed (clang's headers are bundled). This version needs the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (Mitori tells you if it is missing). A version with the runtime included, which needs nothing else, is on [GitHub Releases](https://github.com/MS072300/Mitori/releases/latest)

Open it from **View > Other Windows > Mitori**. The first tab, "Guide", lists what to press for each task.

## Read code

<!-- IMAGE: class-diagram.en.png
![Class diagram](https://raw.githubusercontent.com/MS072300/Mitori/main/docs/images/class-diagram.en.png)
-->

- **Track** every read and write of a variable or call of a function, across the project.
- **Class diagram**, **call graph**, **structure chart**, **sequence and communication diagrams**, **flowchart** (with complexity) and **N-S chart** for a function.
- **#include graph**, **folder dependencies**, **state diagram** of an enum-driven state machine.
- **Virtual functions and memory layout**: overrides, padding and `sizeof`.
- **Lists** of key input, collision pairs, ImGui widgets, tuning values and scene changes.
- **Change diagram**: the functions you changed and what they affect, before committing.
- Export diagrams as PNG images or Mermaid text.

## While debugging

<!-- IMAGE: debug-flowchart.en.png and matrix.en.png
![Execution position on the flowchart](https://raw.githubusercontent.com/MS072300/Mitori/main/docs/images/debug-flowchart.en.png)
![Matrix decoded into translation, rotation and scale](https://raw.githubusercontent.com/MS072300/Mitori/main/docs/images/matrix.en.png)
-->

- **Current values** next to the code and in the class diagram, without typing into Watch.
- **Execution position on the flowchart**, with the path taken.
- **Condition checks** evaluated at every stop (`hp_ >= 0`), with the range where they broke.
- **Changes at each stop**: what changed in `*this` since the same object last stopped.
- **Value history** with a chart and a timing chart, recorded at stops or at write sites (tracepoints).
- **Matrices and vectors** decoded into translation, rotation and scale, with marks for NaN, transposition mix-ups and degrees vs. radians, plus where a NaN came from.
- **Object diagram** of the objects in memory now, with freed or uninitialized pointers marked.
- **Memory leaks** from the CRT report as a table, with "break on this allocation number".

## DirectX 12

<!-- IMAGE: gpu-layout.en.png and pipeline.en.png
![Shader cbuffer vs. C++ struct](https://raw.githubusercontent.com/MS072300/Mitori/main/docs/images/gpu-layout.en.png)
![Pipeline vs. shaders](https://raw.githubusercontent.com/MS072300/Mitori/main/docs/images/pipeline.en.png)
-->

- **Shader buffers vs. C++ structs**: finds 16-byte packing mismatches between `cbuffer` / `StructuredBuffer` and your structs, and shows the values the GPU actually reads.
- **Buffer contents**: vertices and indices as a table and a wireframe, with NaNs, zero rows and bad normals marked.
- **Pipeline vs. shaders**: root signature, input layout, VS → PS, render target formats and root parameter indices cross-checked per `CreateGraphicsPipelineState`.
- **Debug layer messages** explained and linked to candidate lines.
- **COM lifetime**: ComPtr misuse, missing `Release`, current reference counts and leak reports.
- **Heavy per-frame work**: resource creation, shader compilation, file reads and `new` reached every frame from the main loop.

## Project checks

<!-- IMAGE: issues.en.png
![Issues tab](https://raw.githubusercontent.com/MS072300/Mitori/main/docs/images/issues.en.png)
-->

Finds things that work but cause trouble: missing `delete`, missing or git-ignored asset files, absolute paths, Release-only bugs, ImGui `Begin`/`End` mismatches, barrier and fence mistakes that give a wrong image without any error, `memcpy` size bugs, blocking network calls and API keys in code, and whether the project builds right after cloning on another PC. It can also create a clean zip for submission.

## Documentation and feedback

- Full documentation: [README](https://github.com/MS072300/Mitori/blob/main/README.en.md)
- Bugs and feature requests: [GitHub Issues](https://github.com/MS072300/Mitori/issues/new/choose) (also from "Report a bug" at the bottom of the Guide tab, which fills in your versions)
- Changes: [CHANGELOG](https://github.com/MS072300/Mitori/blob/main/CHANGELOG.md)

---

## 日本語

C++（特に DirectX 12 のゲーム）のための Visual Studio 拡張機能です。コードを図や一覧にし、デバッガで止めたときの値を見やすくし、提出の前に気になる所を探します。**コードを書き換えることはありません。** 解析はすべて手元の PC で行い、コードをどこかへ送ることもありません。

<!-- IMAGE: demo.ja.gif
![クラス名にカーソルを置いて「クラス図」を押し、箱をダブルクリックしてコードへ移る](https://raw.githubusercontent.com/MS072300/Mitori/main/docs/images/demo.ja.gif)
-->

- Visual Studio 2022 (17.x) / 2026 (18.x)、x64、Community・Professional・Enterprise
- 画面は日本語と英語（ツール > オプション > Mitori > General で切り替え）
- LLVM は要りません（clang のヘッダを同梱）。この版は [.NET 10 ランタイム](https://dotnet.microsoft.com/download/dotnet/10.0) が要ります（無ければ Mitori が知らせます）。ランタイム入りで何も入れずに動く版は [GitHub の Releases](https://github.com/MS072300/Mitori/releases/latest) にあります

**表示 > その他のウィンドウ > Mitori** で開きます。最初の「使い方」タブに、やりたいこと別にどこを押せばよいかが並んでいます。

### コードを読む

- **追跡**: 変数を読む所・書き換える所、関数を呼ぶ所を、プロジェクト全体から探す。
- **クラス図**・**呼び出し図**・**全体の構造図**・**シーケンス図とコミュニケーション図**・**フローチャート**（複雑さ付き）・**N-S チャート**。
- **#include の図**・**フォルダの依存**・enum で書いた状態の**状態遷移図**。
- **仮想関数とメモリの並び**: どれを上書きしているか、隙間、`sizeof`。
- **一覧**: キー操作・当たり判定の組・ImGui の部品・調整値・シーンの切り替え。
- **変更の図**: コミットの前に、自分が変えた関数とその影響。
- 図は PNG 画像か Mermaid の文で書き出せる。

### デバッグ中

- **今の値**を、ウォッチに打たずにコードの横とクラス図で見る。
- **フローチャートの上で、今どこで止まっているか**と、通ってきた道。
- **条件チェック**（`hp_ >= 0`）を止まるたびに確かめ、破れた範囲を出す。
- **止まるたびの変化**: 同じオブジェクトで前に止まったときから `*this` の何が変わったか。
- **値の履歴**（グラフ・タイミング図）。止まったときか、書き換える所（トレースポイント）で記録。
- **行列とベクトル**を移動・回転・拡大に読み解き、NaN・転置の取り違え・度とラジアンの取り違えに印を付ける。NaN の出どころも探す。
- **オブジェクト図**: 今メモリにあるオブジェクトのつながり。解放済み・初期化していないポインタに印。
- **メモリリーク**: CRT の報告を表にし、「この番号で止める」で確保した瞬間に止められる。

### DirectX 12

- **シェーダーのバッファと C++ の構造体**: `cbuffer`・`StructuredBuffer` と構造体の 16 バイト詰めのずれを探し、GPU が実際に読む値を出す。
- **バッファの中身**: 頂点・インデックスを表とワイヤーフレームで。NaN・全部 0 の行・長さのおかしい法線に印。
- **パイプラインとシェーダー**: `CreateGraphicsPipelineState` ごとに、ルートシグネチャ・入力レイアウト・VS → PS・レンダーターゲットの形式・ルートパラメータの番号を突き合わせる。
- **デバッグレイヤーのメッセージ**の意味と、それらしい行。
- **COM の寿命**: ComPtr の使い方の誤り・`Release` 忘れ・今の参照カウント・リークの報告。
- **毎フレームの重い処理**: メインループから毎フレームたどり着く、リソースの作成・シェーダーのコンパイル・ファイルの読み込み・`new`。

### プロジェクトの確認

動くけれど後で困る所を探します。`delete` し忘れ、無い素材・`.gitignore` で除かれる素材、絶対パス、Release でだけ壊れる所、ImGui の `Begin`/`End` の食い違い、エラーは出ないのに絵がおかしくなるバリア・フェンスの誤り、`memcpy` の大きさの誤り、ゲームを止める通信・コードに書いた API キー、別の PC で clone してそのままビルドできるか。提出用の zip（ゴミ抜き）も作れます。

### 使い方と不具合の報告

- 詳しい使い方: [README](https://github.com/MS072300/Mitori#readme)
- 不具合・要望: [GitHub の Issue](https://github.com/MS072300/Mitori/issues/new/choose)（「使い方」タブの一番下の「不具合を報告する」からも開けます。バージョンが書き込まれた状態になります）
- 変更履歴: [CHANGELOG](https://github.com/MS072300/Mitori/blob/main/CHANGELOG.md)
