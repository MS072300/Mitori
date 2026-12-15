# Developing Mitori

English | [日本語](development.ja.md)

For how to use Mitori, see the [README](../README.en.md). This page covers building, testing, internals, translations and releasing.

## Requirements

| What | Why |
|---|---|
| Visual Studio 2026 (workloads "Visual Studio extension development" and "Desktop development with C++") | Build and debug. 2026 is needed to build the .NET 10 analysis server |
| .NET 10 SDK | Builds the analysis server, the tests and the Localizer (`global.json` requires 10.0.100 or later) |

LLVM is not required. The clang built-in headers (`stddef.h`, `intrin.h`, ...) are checked in under `third_party/clang/21/include`
and copied to `clang\21` in the analysis server's output (see "Updating the clang headers" below).

## Layout

```
src/
  Mitori/            The Visual Studio extension (.NET Framework 4.8, runs inside VS, WPF)
  Mitori.Analyzer/   The analysis server (.NET 10, child process, libclang)
  Mitori.Protocol/   Types shared by both, and the language switch (netstandard2.0)
tests/
  Mitori.Tests/      Automated tests of the analysis server (xunit). Really parses the C++ in Fixtures
tools/
  Localizer/         Builds and checks the English table (en.json)
  Update-ClangHeaders.ps1   Copies the clang built-in headers into third_party
third_party/
  clang/             clang built-in headers and LICENSE.TXT (Apache-2.0 WITH LLVM-exception)
  THIRD-PARTY-NOTICES.txt   Licenses of the libraries shipped in the VSIX
docs/
  smells-spec.md     Rules of the "Issues" checks (design notes, Japanese)
```

```
[VS] Mitori.dll ──named pipe (JSON-RPC)──▶ Mitori.Analyzer.exe ──▶ libclang.dll
      │                                       │
      ├ reads .vcxproj settings                ├ parses as clang-cl
      ├ tool window / Output window            ├ project-wide index (%LOCALAPPDATA%\Mitori\Index)
      └ debugger events                        └ returns diagrams, lists and issues
```

### Why analysis runs in a separate process

- Extensions inside VS run on .NET Framework 4.8, but ClangSharp for .NET Framework stops at libclang 16.
  The MSVC standard library requires Clang 19 or later (20 or later with VS 2026), so an old libclang cannot even read `<vector>`.
- If libclang crashes, Visual Studio stays up. The analysis server is restarted on the next request.

### Why a named pipe instead of stdin/stdout

When .NET Framework writes to a child process's standard input, depending on the console settings it may prepend a BOM (`EF BB BF`),
which breaks the JSON-RPC header (this actually happened). A pipe is not affected by encodings.

### Key design points

| Design | Where |
|---|---|
| Reference kinds (read, write, read/write, call, address taken, ...) | `Mitori.Protocol/Symbols/SymbolReference.cs` |
| Graph model independent of the drawing library (diagrams, Mermaid export) | `Mitori.Protocol/Graphs/GraphModel.cs` |
| Debugger events gathered in one place | `Mitori/Debugging/DebuggerEventHub.cs` |
| Language of the UI and analysis results | `Mitori.Protocol/Localization/Text.cs` |

## Build and run

1. Open `Mitori.sln` in Visual Studio 2026
2. Set `Mitori` as the startup project and press F5 (an experimental instance of VS starts)
3. In the experimental instance, open a C++ project (as a solution) and open a `.cpp` file
4. Open the tool window with View > Other Windows > Mitori

From the command line:

```powershell
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" Mitori.sln -restore -p:Configuration=Release -p:DeployExtension=false
```

This produces `src\Mitori\bin\Release\net48\Mitori.vsix`, which also contains the analysis server (the `Analyzer\` folder, including the clang headers).

For the version with the runtime included (the analysis server bundled with .NET 10), run the following as well. It produces `Mitori-dotnet-included.vsix` (about 77 MB).

```powershell
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" src\Mitori\Mitori.csproj -restore -p:Configuration=Release -p:DeployExtension=false -p:MitoriIncludeRuntime=true
```

Both are built into the same output folder, and the later build cleans up the earlier `.vsix`. If you need both, copy each one elsewhere after building it.

## Tests

```powershell
dotnet test tests/Mitori.Tests
```

- `PitfallCheckerTests`: checks that the Rendering, Memory and Network issues (× and !) appear on the expected lines of `Fixtures/Pitfalls/Bugs.cpp` (intentionally buggy code),
  and that nothing appears for `Fixtures/Clean/Clean.cpp` (correct code). Line numbers are written in the tests, so do not change line endings of Fixtures (`-text` in `.gitattributes`).
- `CrtLeakParserTests`, `BufferInspectorTests`: check the extension-side readers (memory leak list, buffer marks) without Visual Studio (the sources are linked).
- `TranslationTests`: the English table loads, `{0}` placeholders match, and no Japanese remains in English values.
- Tests build their index in a temporary folder (environment variable `MITORI_INDEX_DIR`).

CI (`.github/workflows/build.yml`) runs the translation check, the tests and the VSIX build with warnings as errors, and keeps the VSIX as an artifact.

## Trying the analysis server alone

```powershell
src\Mitori.Analyzer\bin\Debug\net10.0\win-x64\Mitori.Analyzer.exe parse path\to\file.cpp /std:c++20 /DUNICODE
```

Arguments are in clang-cl form. Without include paths, clang finds the installed Visual Studio automatically.
The CLI's own output is Japanese only (it is a developer tool); the analysis results inside become English with `MITORI_LANG=en`.

| Command | What it does |
|---|---|
| `parse <file> args…` | Parses and prints diagnostics and declarations |
| `refs <file> <line> <column> args…` | Track |
| `class <file> <line> <column> args…` | Class diagram |
| `inspect <file> <line> <column> args…` | Virtual functions and memory layout |
| `calls <file> <line> <column> args…` | Call graph (also prints Mermaid) |
| `flow <file> <line> <column> args…` | Flowchart and complexity |
| `includes <file> args…` | #include graph |
| `states <file> <line> <column> args…` | State diagram (also prints Mermaid) |
| `index <folder> <file> <line> <column> args…` | Builds an index of the folder's .cpp files, then runs track, class diagram, details, virtual functions and call graph |
| `gpu <folder> args…` | Builds an index of the folder's .cpp files, then compares the shader buffers under the folder (the variables below switch it to the other project checks) |

Environment variables:

| Variable | Meaning |
|---|---|
| `MITORI_LANG` | `ja` / `en`. Language of the analysis results (the extension passes its setting this way) |
| `MITORI_INDEX_DIR` | Folder for the index (default `%LOCALAPPDATA%\Mitori\Index`) |
| `MITORI_CLANG_RESOURCE_DIR` | Location of the clang built-in headers (`...\lib\clang\21`). Used before the bundled ones |
| `MITORI_DEPS` | Class diagram dependencies. 0 = none, 1 = center class, 2 = all |
| `MITORI_GPU` | Part of the buffer name to print rows for in `gpu`. `*` for all |
| `MITORI_COM` | If set, `gpu` prints COM ownership instead |
| `MITORI_PIPE` | If set, `gpu` prints the pipeline cross-check instead. The value is part of the function name to print rows for (`*` for all) |
| `MITORI_FRAME` | If set, `gpu` prints heavy per-frame work instead. `*` also prints the path from the main loop |
| `MITORI_SMELLS` | If set, `gpu` prints the issues instead (also reads the .vcxproj directly in the folder). `*` also prints reasons and evidence |
| `MITORI_PITDUMP` | If set, `gpu` dumps the raw facts (calls, assignments) used by the Rendering, Memory and Network checks. The value is part of a call name (`*` for counts only) |
| `MITORI_ENUM` | Part of the enum name to draw in `states` |
| `MITORI_VERBOSE` | If set, `states` also prints the location and statement of each transition |
| `MITORI_ZIP` | Path of a zip. If set, `gpu` creates a submission zip instead |
| `MITORI_LISTS` | If set, `gpu` prints the lists instead. `*` or a selection of `input,collision,imgui,tuning,scene` |
| `MITORI_CHANGES` | `HEAD`, `HEAD~1`, etc. If set, `gpu` prints the contents of the change diagram instead |
| `MITORI_NAN` | `file\|line\|expression`. If set, `gpu` prints the NaN source instead |
| `MITORI_SEQ` | `file\|line\|column`. Sequence diagram (depth from `MITORI_DEPTH`) |
| `MITORI_NS` | `file\|line`. N-S chart |
| `MITORI_STRUCT` | `*` or the name of the function to start from. Structure chart (depth from `MITORI_DEPTH`) |
| `MITORI_FOLDERS` | `1`, `2`, `3`. Append `+` to include outside folders. Folder dependency diagram |

The CLI index stays in `%LOCALAPPDATA%\Mitori\Index\cli-*.json.gz`; delete it when you are done.

## Translations

The UI, the guide and the analysis results are available in Japanese and English. The Japanese text itself is the key,
and English lives in `src/Mitori.Protocol/Localization/en.json` as "Japanese → English" (the same idea as gettext).

### Writing code

```csharp
using static Mitori.Localization.Text;

L("調べる")                        // text without values
F($"{count} 個のファイル")          // text with values. The key is "{0} 個のファイル"
Paren(name)                        // a parenthetical. Japanese （name）, English " (name)"
Gap                                // space between items. Japanese full-width space, English two spaces
Bullet                             // line marker. Japanese ・, English •
string.Join(L("・"), items)         // separator. ", " in English
```

- In XAML, add `xmlns:l="clr-namespace:Mitori.Infrastructure"` and write `Text="{l:T '調べる'}"`.
- Context menu labels use the Japanese text in the .vsct as the key; the command sets `Text = L("…")` when it is created (with `<CommandFlag>TextChanges</CommandFlag>` in the .vsct).
- Do not make decisions by comparing displayed text (it differs in English). Keep kinds as enums or bools. If you must compare, compare with `L("…")` too.
- When sentences are concatenated, English needs a space in between. Start the English of the appended sentence with a space.
- `Program.cs` (the analysis server CLI) is a developer tool and stays Japanese.

### How the language is chosen

- Tools > Options > Mitori > General > Language: Auto (follows the VS UI language) / Japanese / English. Restart Visual Studio after changing it.
- The extension sets `Text.Language` at startup and passes it to the analysis server in the `MITORI_LANG` environment variable.
- The index records the language it was built in and is rebuilt when the language changes (it contains analysis text).

### After adding or changing text

```powershell
dotnet run --project tools/Localizer -- extract   # collects L(), F() and {l:T} from the code and adds them to en.json (with empty English)
dotnet run --project tools/Localizer -- check     # fails with a list if any text has no English (also runs in CI)
```

`extract` reorders en.json in the order the text appears in the code and lists unused entries (remove them by hand).
Fill in the empty English values, then run `check` and `dotnet test` (`TranslationTests`).

To wrap old code in bulk, use `Localizer rewrite <folder|file>…` (wraps Japanese strings in `L()` / `F()`) and
`Localizer xaml <file>…` (turns Japanese text in XAML into `{l:T}`). Both list what they did not wrap (such as strings with only full-width symbols) for a human to decide.

### Adding a language

1. Create `<language>.json` in the same format as `en.json` (keys stay Japanese) and add it as an EmbeddedResource in `Mitori.Protocol.csproj` (LogicalName `Mitori.Localization.<language>.json`).
2. Extend `Text.Detect` and `Text.Lookup` from the two languages "ja" and "en" to the table's language.
3. Add it to `MitoriLanguage` in `MitoriOptions`.

## Updating the clang headers

After raising the major version of ClangSharp (libclang), install LLVM of the same major version and run:

```powershell
winget install LLVM.LLVM
.\tools\Update-ClangHeaders.ps1
```

The headers are copied to `third_party/clang/<major>/include` and the version is written to `VERSION.txt`. Delete the folder of the old major version.

## Releasing

1. Raise `Version` in `src/Mitori/source.extension.vsixmanifest` and add an entry to `CHANGELOG.md`.
2. Commit, push `main`, and make sure CI (`build`) passes.
3. Push a tag with the same version: `git tag v0.1.0` and `git push origin v0.1.0`.
   `.github/workflows/release.yml` checks that the tag matches the manifest `Version` and that `CHANGELOG.md` has a `## 0.1.0` section,
   runs the translation check, tests and Release build, and publishes a GitHub Release with `Mitori.vsix`, `Mitori-dotnet-included.vsix` and that changelog section.
   Only the standard version (`Mitori.vsix`) goes to the Marketplace (an extension ID can be published only once).
4. Marketplace: using `docs/marketplace/publishManifest.json` and `docs/marketplace/overview.md`, run
   `VsixPublisher.exe publish -payload Mitori.vsix -publishManifest docs/marketplace/publishManifest.json -personalAccessToken <PAT>`
   (`VsixPublisher.exe` is in `VSSDK\VisualStudioIntegration\Tools\Bin` of Visual Studio. Create the PAT in Azure DevOps with the Marketplace "Manage" scope).
   Before the first publish, replace `publisher` in `publishManifest.json` with your Marketplace publisher ID,
   and make `Publisher` in `source.extension.vsixmanifest` the same as the publisher's display name.

## Rules of the "Issues" checks

What each check looks at and what it does not report is described in [smells-spec.md](smells-spec.md) (Japanese).
