# Changelog

All notable changes are recorded here. Versions follow [Semantic Versioning](https://semver.org/).
（日本語は各版の後半）

## 0.1.0 — first public release

### English

- Renamed from Kann to **Mitori**. The index and the "Don't show this item" list moved from `%LOCALAPPDATA%\Kann` to `%LOCALAPPDATA%\Mitori` (hidden items are carried over automatically; the old index is not used).
- **English UI.** The UI, the guide and the analysis results are available in English and Japanese. Choose in Tools > Options > Mitori > General (Auto / Japanese / English).
- clang's built-in headers are bundled, so LLVM no longer needs to be installed.
- Two downloads: `Mitori.vsix` (needs the .NET 10 runtime) and `Mitori-dotnet-included.vsix` (about 30 MB larger, needs nothing else). With the standard version, the Mitori window shows a bar when the .NET 10 runtime is missing.
- Released under the MIT License. Licenses of bundled components are in `third_party/THIRD-PARTY-NOTICES.txt`.
- Features included in this release:
  - Read code: Track, declarations, class diagram, call graph, change diagram, structure chart, sequence and communication diagrams, flowchart and complexity, N-S chart, #include graph, folder dependencies, state diagram, virtual functions and memory layout, lists (key input, collisions, ImGui, tuning values, scene changes), exporting diagrams.
  - While debugging: current values, execution position on the flowchart, condition checks, changes at each stop, value history and timing chart, matrices and vectors (with NaN source), object diagram, memory leaks.
  - DirectX: shader buffers vs. C++ structs (with values at the stop), buffer contents, pipeline vs. shaders, debug layer messages, COM lifetime, heavy per-frame work.
  - Project checks (Issues tab): missing delete, loaded files, file names, junk, code, rendering, memory, network, D3D12, submission, and the submission zip.
- Automated tests and CI (build, translation check, tests) on GitHub Actions.

### 日本語

- 名前を Kann から **Mitori** に変えた。索引と「この件は出さない」の保存先は `%LOCALAPPDATA%\Kann` から `%LOCALAPPDATA%\Mitori` へ（「この件は出さない」は自動で引き継ぐ。前の索引は使わない）。
- **英語に対応。** 画面・使い方・解析の結果を日本語と英語で出せる。ツール > オプション > Mitori > 全般（自動 / 日本語 / 英語）で選ぶ。
- clang の組み込みヘッダを同梱した。LLVM を入れなくてよい。
- 2 つの版を出す: `Mitori.vsix`（.NET 10 のランタイムが要る）と `Mitori-dotnet-included.vsix`（約 30 MB 大きいが、何も入れずに動く）。ふつうの版では、ランタイムが無いと Mitori のウィンドウの一番上に帯を出す。
- MIT ライセンスで公開。同梱しているものの使用許諾は `third_party/THIRD-PARTY-NOTICES.txt`。
- この版に入っている機能:
  - コードを読む: 追跡・宣言・クラス図・呼び出し図・変更の図・構造図・シーケンス図とコミュニケーション図・フローチャートと複雑さ・N-S 図・#include の図・フォルダの依存・状態遷移図・仮想関数とメモリの並び・一覧（キー操作・当たり判定・ImGui・調整値・シーンの切り替え）・図の書き出し。
  - デバッグ中: 値の取得・フローチャート上の実行位置・条件チェック・止まるたびの変化・値の履歴とタイミング図・行列とベクトル（NaN の出どころ）・オブジェクト図・メモリリーク。
  - DirectX: シェーダーのバッファと C++ の構造体の比較（止まっている所の値）・バッファの中身・パイプラインとシェーダーの突き合わせ・デバッグレイヤーのメッセージ・COM の寿命・毎フレームの重い処理。
  - プロジェクトの確認（「気になる所」タブ）: delete し忘れ・読むファイル・ファイル名・ゴミ・コード・描画・メモリ・通信・D3D12・提出・提出用 zip。
- 自動テストと CI（ビルド・翻訳の確認・テスト）を GitHub Actions に。
