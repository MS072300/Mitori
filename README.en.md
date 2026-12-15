# Mitori

English | [日本語](README.md)

A Visual Studio extension that turns C++ code (especially DirectX 12 games) into diagrams and lists, makes values easier to see when the debugger stops, and finds issues before you submit. It never rewrites your code.

<!-- IMAGE: docs/images/demo.en.gif (see the shot list in docs/images/README.md). Remove the comment markers once the file exists.
![Put the cursor on a class, press Class diagram, double-click a box to jump to the code](docs/images/demo.en.gif)
-->

[Installation](#installation) · [Find a feature by task](#find-a-feature-by-task) · [Bugs and requests](#bugs-and-requests) · [Changelog](CHANGELOG.md)

- Supports Visual Studio 2022 (17.x) / 2026 (18.x), x64, Community, Professional and Enterprise
- UI, guide and analysis results in English and Japanese (see "Language" below)
- All analysis runs locally on your PC. Your code is never sent anywhere
- The name comes from 見取り図 (mitorizu, "sketch plan"). Before 0.1 it was called Kann (the index and the "Don't show this item" list moved from `%LOCALAPPDATA%\Kann` to `%LOCALAPPDATA%\Mitori`. The old hidden items are carried over the first time you open the tool window. The old index is not used, so `%LOCALAPPDATA%\Kann` can be deleted)

## Find a feature by task

The tool window is at View > Other Windows > Mitori. When opened, it first shows the "Guide" tab (an introduction for first-time users and the same "by task" table as this one; click a tab name to go to that tab). From other tabs, the "? Guide" button at the top brings you back.
Tabs are split into five groups (Read code, While debugging, DirectX, Project checks, Guide). Choose a group in the upper row and a tab in the lower row (see "Switching tabs" below).
The first time, open a solution and wait until the top line changes from `Index: building n / m files` to `Index: whole project, m files` (many features use the index; they work while it is building, but only with what is done so far).
If a button cannot be pressed, hover over it to see what enables it.

| | Task | What to press | Tab | Details |
|---|---|---|---|---|
| Read code | Find where a variable or function is used | "Track symbol at cursor" | Track | [Details](#track-track-tab) |
| Read code | See class relationships as a diagram | "Class diagram" | Class diagram | [Details](#class-diagram-class-diagram-tab) |
| Read code | See who calls a function and what it calls | "Call graph" | Call | [Details](#call-graph-call-tab) |
| Read code | See the flow and complexity of a function | "Flowchart" | Flow | [Details](#flowchart-and-complexity-flow-tab) |
| Read code | See a function as an N-S chart (nested boxes), e.g. for a submission document | Show the "Flowchart" and set "Diagram:" to "N-S chart" | Flow | [Details](#n-s-chart) |
| Read code | See which object calls what, in which order | Put the cursor inside a function and press "Sequence diagram" | Sequence | [Details](#sequence-and-communication-diagrams-sequence-tab) |
| Read code | See the structure of the whole program (from main down) on one page | "Structure chart" in the tab | Call | [Details](#structure-chart) |
| Read code | See dependencies between folders (how engine and game are split) | "Folder dependencies" in the tab | #include | [Details](#folder-dependencies) |
| Read code | See state (enum) transitions as a diagram | "State diagram" | States | [Details](#state-diagram-states-tab) |
| Read code | See #include connections | "#include" | #include | [Details](#include-graph-include-tab) |
| Read code | See virtual function overrides and memory layout | "Virtual functions and layout" | Virtual functions and layout | [Details](#virtual-functions-and-memory-layout-virtual-functions-and-layout-tab) |
| Read code | List key input, collisions, ImGui, tuning values and scene changes | "Build list" in the tab | Lists | [Details](#lists-lists-tab) |
| Read code | See the functions you changed and their impact (before committing, for review) | "Change diagram" in the Call tab | Call | [Details](#change-diagram) |
| Submission & cleanup | Find leaks, unreadable files, odd file names and junk | "Check" in the tab (while not debugging) | Issues | [Details](#issues-issues-tab) |
| Submission & cleanup | Check that it runs right after cloning on another PC | "Check" in the tab → the "Submission" checkbox | Issues | [Details](#submission) |
| Submission & cleanup | Create a zip for submission | "Submission zip…" in the tab | Issues | [Details](#submission-zip) |
| Submission & cleanup | Find unused assets and assets that are too heavy | "Check" in the tab → the "Junk" checkbox | Issues | [Details](#junk) |
| Submission & cleanup | Find why it crashes only in Release | "Check" in the tab → the "Code" checkbox | Issues | [Details](#code) |
| Submission & cleanup | Find wrong memcpy sizes and writes past mapped memory | "Check" in the tab → the "Memory" checkbox | Issues | [Details](#memory) |
| Submission & cleanup | Check that networking does not freeze the game, certificates, and API keys in code | "Check" in the tab → the "Network" checkbox | Issues | [Details](#network) |
| DirectX | The image is wrong without errors (everything at the same position, flickering, nothing visible, wrong orientation) | "Check" in the Issues tab → the "Rendering" checkbox | Issues | [Details](#rendering) |
| DirectX | See buffer contents such as vertices and indices as a table and a wireframe (NaN, all zero, normals, out-of-range indices) | Stop, enter an expression in the tab and press "Read" | Buffer | [Details](#buffer-contents-buffer-tab) |
| DirectX | Check that shader cbuffers and C++ structs line up | "Compare with shaders" in the tab | GPU | [Details](#shader-buffers-vs-c-structs-gpu-tab) |
| DirectX | See which values the GPU actually reads | Stop, select a buffer in the GPU tab and press "Read values at the stop" | GPU | [Details](#values-at-the-stop-constant-buffer-contents) |
| DirectX | PSO creation fails, or nothing is drawn | "Check pipeline" in the tab | Pipeline | [Details](#pipeline-vs-shaders-pipeline-tab) |
| DirectX | Understand debug layer errors and where they come from | Just start debugging | D3D | [Details](#debug-layer-messages-d3d-tab) |
| DirectX | It gets slower over time, or memory keeps growing | "Find heavy per-frame work" in the tab | Per frame | [Details](#heavy-per-frame-work-per-frame-tab) |
| DirectX | Check missing COM Releases and ownership | "Check ownership" in the tab; stop and press "Current reference counts" | COM | [Details](#com-lifetime-com-tab) |
| While debugging | See values at the stop without typing them into Watch | Just stop | Track, class diagram detail pane | [Details](#current-values-track-tab-class-diagram-detail-pane) |
| While debugging | See where in the flowchart execution is stopped | Just stop (with the flowchart shown) | Flow | [Details](#execution-position-on-the-flowchart-flow-tab) |
| While debugging | Get notified when a condition like `hp_ >= 0` breaks | Write the condition in the tab and press "Add" | Condition | [Details](#condition-checks-condition-tab) |
| While debugging | See what changed since the last stop | Turn on "Compare the members of this at every stop" in the tab | Changes | [Details](#changes-at-each-stop-changes-tab) |
| While debugging | See when and where a value changed, in time order | "Add" an expression in the tab; "Record values at write sites" in the Track tab | History | [Details](#value-history-history-tab) |
| While debugging | Line up changes of several values and states on the same timeline | Open "Chart" in the History tab and choose "Timing chart" | History | [Details](#timing-chart) |
| While debugging | See what a matrix or vector does (translation, rotation, scale) | Turn on "Read at every stop" in the tab | Matrix | [Details](#matrices-and-vectors-at-the-stop-matrix-tab) |
| While debugging | Find where a NaN came from | Stop, select the NaN row in the Matrix tab and press "NaN source" | Matrix | [Details](#nan-source) |
| While debugging | See how the objects currently in memory are connected | Stop and press "Draw with current values" in the tab | Object diagram | [Details](#object-diagram-at-the-stop-object-diagram-tab) |
| While debugging | List memory you forgot to delete, and stop at the moment it was allocated to find the `new` | Just end debugging; select one and press "Break on this number and start debugging" | Memory leaks | [Details](#memory-leaks-memory-leaks-tab) |

## Installation

### Requirements

- Visual Studio 2022 (17.x) or 2026 (18.x) (Community, Professional or Enterprise) with the "Desktop development with C++" workload.
- .NET 10 Runtime (x64), for the standard version (`Mitori.vsix`) only. The version with the runtime included does not need it (see "Two versions" below).
  Check with `dotnet --list-runtimes`: there should be a `Microsoft.NETCore.App 10.` line.
  Without it, a bar at the top of the Mitori window says the .NET 10 runtime is not installed.
  Install ".NET Runtime 10" x64 from the [download page](https://dotnet.microsoft.com/download/dotnet/10.0) and press "I installed it, check again" in the bar.

LLVM is not required (the clang built-in headers are bundled).

### Two versions

| Version | Size | .NET 10 runtime | Available from |
|---|---|---|---|
| `Mitori.vsix` (standard) | about 45 MB | Install it yourself | Marketplace, GitHub Releases |
| `Mitori-dotnet-included.vsix` (runtime included) | about 77 MB | Included; works with nothing else installed | GitHub Releases |

The features are the same. Install one of them (the one installed later replaces the other).
Choose the standard version if you can install the .NET 10 runtime, and the runtime-included version if you can't (on a school PC, for example) or aren't sure.

### Install

- From the Visual Studio Marketplace: search for "Mitori" on the Browse tab of Extensions > Manage Extensions and press "Install" ("Download" in older versions); it is installed when you close Visual Studio.
- From a `.vsix`: close all instances of Visual Studio and double-click `Mitori.vsix` or `Mitori-dotnet-included.vsix` from [GitHub Releases](https://github.com/MS072300/Mitori/releases/latest) (or one you built yourself, see [Development](docs/development.md)).
  In the VSIX Installer, check the Visual Studio versions to install into and press "Install".

Start Visual Studio and open the tool window with View > Other Windows > Mitori. If Mitori appears under Extensions > Manage Extensions > Installed, it is installed.

### Update and uninstall

- If installed from the Marketplace, updates appear in Manage Extensions > Updates. For a `.vsix`, install the new one the same way.
- Uninstall: Extensions > Manage Extensions > Installed > Mitori > Uninstall, then close Visual Studio.
- The index (`%LOCALAPPDATA%\Mitori`) remains after uninstalling. Delete the folder if you no longer need it (it is rebuilt the next time).

### Language

Choose it in Tools > Options > Mitori > General > Language.

| Value | Language |
|---|---|
| Auto (default) | Japanese if the Visual Studio UI language is Japanese, otherwise English |
| Japanese | Japanese |
| English | English |

Restart Visual Studio after changing it. The index is rebuilt when the language changes (it contains analysis text).

## Using the tool window

### Opening and getting started

- Tool window: View > Other Windows > Mitori.
- Editor right-click menu: "Mitori: Track Symbol at Cursor", "Mitori: Show Class Diagram", "Mitori: Show Virtual Functions and Layout",
  "Mitori: Show Call Graph", "Mitori: Show Flowchart", "Mitori: Show #include Graph". The tool window opens and shows that tab.
- All of them start from the editor's cursor position. The settings of the open C++ file (include paths, macros) are read from the current configuration of its .vcxproj.
  Open the project as a solution (with "Open Folder" the settings cannot be read).

### Buttons at the top

| Button | What it does | Result tab |
|---|---|---|
| Track symbol at cursor | Lists where the variable, function or type at the cursor is used | Track |
| Class diagram | A class diagram centered on the class at the cursor | Class diagram |
| Call graph | Callers and callees of the function at the cursor | Call |
| Sequence diagram | Which object calls what, in which order, inside the function at the cursor (not in the right-click menu) | Sequence |
| Flowchart | The flow of the function at the cursor (can be switched to an N-S chart), and the complexity of the functions in the file | Flow |
| State diagram | A state diagram of the enum representing states in the current file (not in the right-click menu) | States |
| #include | The #include diagram of the current file | #include |
| Virtual functions and layout | Virtual functions and memory layout of the class at the cursor | Virtual functions and layout |
| Analyze file | Lists the declarations in the current file and writes parse errors to "Mitori" in the Output window | Declaration |
| Analyzer info | Shows the analysis server's clang version, built-in header location and process ID (to check it is running) | — |
| ? Guide | What it can do, the three ways to use it (from the cursor, project checks, stop and look), how to read the screen, by task (with links to tabs), troubleshooting | Guide |
| Re-collect index | Re-collects the solution's .cpp files and settings (after switching configurations) | — |

Buttons wrap when the window is narrow. Their icons match the tab headers below (the result appears in the tab with the same icon).

Lines below the buttons:

- `Index: …`: the state of the project-wide index (see "Project-wide index" below).
- Bold line: what was examined (target name or file). Below it: counts, scope and time taken.
- `Reading: OK` / `Reading: n parse errors`: tells you whether Mitori could read the code correctly (it is not a list of errors in your code).
  If it is not 0, results may be incomplete. "Analyze file" shows which errors in "Mitori" in the Output window (double-click a `file(line,column): error: …` line to go there).

### Switching tabs

There are 24 tabs, so they are grouped and chosen in two rows.

| Group | Tabs | When |
|---|---|---|
| Read code | Track, Class diagram, Call, Sequence, Flow, States, #include, Virtual functions and layout, Declaration | Build diagrams and lists from the cursor position |
| While debugging | History, Condition, Changes, Matrix, Object diagram, Memory leaks | Stop in the debugger and look at values at the stop; look at leaks when debugging ends |
| DirectX | GPU, Pipeline, Buffer, D3D, COM | Shaders, pipeline, buffer contents, debug layer, COM |
| Project checks | Issues, Per frame, Lists | Check the whole project (the cursor position does not matter) |
| Guide | Guide | What it can do, where to click, troubleshooting |

- Clicking a group in the upper row returns to the tab last open in that group. The right end of the lower row describes the group in one line.
- A red `×n` = number of things to fix, an orange `!n` = number of warnings. They appear next to tabs and next to groups (the total of their tabs), so you notice problems even while in another group.
- Pressing a button at the top ("Class diagram", etc.) switches to the result tab and its group automatically.
- Hover over tabs and groups to see what they do.

### Common operations

- Double-click a row in a list or a box in a diagram to go to that code.
- Diagrams: Ctrl + wheel to zoom, drag empty space to pan. "Fit to window" shows everything; "100%" resets the zoom and centers the center box.
  Hover over a line for an explanation. Use the buttons below a diagram to export it (see "Exporting diagrams").
- The legend (above a diagram) shows lines, box shapes and marks as small samples that look the same as in the diagram (also for sequence diagrams, N-S charts and timing charts).
- Tooltips on buttons and headers wrap and stay for 30 seconds.
- `×n` (red) and `!n` (orange) on tab headers: "Condition ×n" = broken conditions, "GPU ×n" = misaligned buffers, "Pipeline ×n" = pipelines with mismatches, "Matrix ×n" = matrices and vectors with problems (×) at the stop, "D3D ×n" = kinds of debug layer errors, "Per frame ×n" = heavy work that always runs every frame, "COM ×n" = ownership to fix and leaks, "Issues ×n" = issues that should be fixed (×),
  "Buffer ×n" = × rows in the buffer read (NaN, infinity, zero normals) (if there is no ×, "!n" = ! rows such as all zero or normal length), "Memory leaks ×n" = blocks of memory not deleted,
  "States !n" = warnings in the state diagram (states not reached from anywhere, states without a case, two transitions on the same condition), "Object diagram !n" = suspicious values such as pointers to freed memory,
  "Lists !n" = warnings in the lists (the same key checked as just pressed in different functions of the same scene, the same label twice in the same ImGui window).
- Features that work with the debugger (execution position on the flowchart, current values, conditions, history, changes, matrices, D3D messages, reference counts, current state in the state diagram, object diagram, buffer) only run when execution stops. They do nothing while the game is running.
  The memory leak list only reads the Output window once when debugging ends.
- "Current values" at a stop (the current value column of the Track tab, values in the class diagram detail pane) are read only while you look at that tab. Other tabs read them when you open them.
  Each expression is asked to the debugger one by one (up to 80), so reading all of them at every stop would slow down stepping with F10.
  Also, values are read after Visual Studio finishes drawing the stopped state, and when F10 is pressed repeatedly only the last stop is read.

### Known issues

- When several variables are declared on one line, like `std::string a, b;`, the second and later ones are shown as "Declaration" instead of "Definition" (the tracking result itself is correct).

## Track (Track tab)

Lists where and how the variable, member variable, function or type at the cursor is used ("Track symbol at cursor", or the right-click menu).

- Scope: the whole project (as far as the index is built). Before the index is built, this file and the headers it #includes. The scope is shown in the line at the top.
- Kind column: Definition / Declaration / Read / Write (`x = 1`) / Read/write (`x += 1`, `x++`) / Address taken (`&x`, passing as a non-const reference; it cannot be followed from there) /
  Call / Used as type / Inheritance (overrides, base class specifiers). Rows that change the value (write, read/write, address taken) are bold.
- "Show": filter by All / Changes / Read / Call / Definitions and declarations. The counts at the top are "n writes / n reads / n calls".
- "Function" column: the function containing the row. Double-click a row to go to it.
- "Record values at write sites": available only while tracking a variable. Places tracepoints on the lines that change it and records the value each time they run in the "History" tab (see "Value history").
- "Current value": only while stopped in the debugger (see "Current values").

## Declarations (Declaration tab)

"Analyze file" lists the declarations in the current file (not including the headers it #includes) by kind, name and location. Declarations without a body are marked "(declaration only)".
Double-click to go there. Parse errors (in the same format as compile errors) go to "Mitori" in the Output window.

## Class diagram (Class diagram tab)

<!-- IMAGE: docs/images/class-diagram.en.png (shot list in docs/images/README.md). Remove the comment markers once the file exists.
![Class diagram of Object3d with the detail pane](docs/images/class-diagram.en.png)
-->

Draws a diagram centered on the class at the cursor. The cursor can be on the class name, inside a member function, or on a member variable (its type's class).
If the cursor is on a parameter or variable, its type becomes the center (on `const SpawnSettings& settings` it is `Boss::SpawnSettings`).
The center class gets a "Center" tag, and the top line starts with "Center: …". If the center is a nested type, the outer class is added and connected with a nested line.
"100%" brings the center class to the middle of the screen (the same for call graphs, flowcharts and #include graphs).

- Scope: base classes all the way up, derived classes up to the "Derived classes" levels (default 2), member types up to the "Member types" levels (default 1). Up to 40 classes in total.
- Classes in the whole solution are included (see "Project-wide index" below). Classes from system headers such as the standard library are not shown.
  Before the index is built, only "the open file and the headers it #includes" are used. Which one was used is shown below the result as "Scope: …".
- Lines (UML notation): ownership is split by "who decides the lifetime". If several are held, as in `std::vector<T>`, the line is named `name[*]`.

  | Line | Written as | Meaning |
  |---|---|---|
  | Inheritance (blue, hollow triangle) | `: public Base` | The triangle points to the base class |
  | Composition (orange, filled diamond) | value, `unique_ptr`, `vector<unique_ptr<T>>` | Destroyed with its owner (the diamond side is the owner) |
  | Aggregation (green, hollow diamond) | `shared_ptr`, `ComPtr` | Shared with others. Can live on independently |
  | Association (light blue, arrow) | raw pointer, reference, `weak_ptr`, `static` member | Only points to it. Someone else decides the lifetime |
  | Dependency (gray, dashed arrow) | not held as a member; used in parameters, return values or inside functions (local variables, `new`, `Foo::Func()`) | Only uses it. Shown only when chosen in "Dependencies" |
  | Nested (gray, ⊕) | `class Boss { struct SpawnSettings {…}; };` | The ⊕ side is the outer class. If the outer class also has a member of that type, only the ownership line is drawn |

  Ownership is decided by how the type is written, looking at the outermost form (`vector<unique_ptr<T>>` is unique_ptr, `unique_ptr<T>*` is a pointer).
  A raw pointer is actually an owner if you `new` / `delete` it yourself, but that cannot be told from the type, so it is shown as an association (noted in the line description).
- Dependencies: "Hide" by default (types used everywhere, like `Vector3`, would produce a great many lines).
  "Center class" adds the classes used by the center class and the classes that use it, and draws lines only between them and the center.
  "All" draws lines between all classes in the diagram. No dependency line is drawn where an inheritance or ownership line already exists in the same direction.
  It is built from the same reference list as Track (the current analysis for what the current file can see, the index for the rest). Parameters, return values and bodies of member functions are covered.
- Contents: `+` public / `#` protected / `-` private. `override` is added when a function overrides a base virtual function, even if not written.
- Members: number of members shown in each class box (Up to 12 (default) / Up to 30 / Hide / All). See everything in the detail pane or the "Declaration" tab.
- Display: "Concept" (default) abbreviates, as in `hp : int`, `enemies : Enemy[]`, `Update(dt) override`.
  Namespaces, const, the kind of pointer or smart pointer and parameter types are omitted, and destructors, `= default` / `= delete` and assignment operators are not shown.
  "Code" shows C++ declarations as written.
- Group by: Solution Explorer folders (filters) (default), namespaces, or no grouping.
  "Header Files" and "Source Files" are not functional groupings, so they are ignored; classes from files not in the project are grouped as "Outside the project".
- Layout is computed with MSAGL (Microsoft Automatic Graph Layout) and drawn with WPF.

### Detail pane (right of the diagram)

Click a class to show its details on the right of the diagram (right after drawing, the center class). It lists what does not fit in the diagram.
Drag the splitter to change the width (drag it to the right edge to hide it).

- Kind (class / struct / abstract class), namespace, `sizeof` / `alignof` (x64 MSVC rules), location of the definition.
- Base classes, derived classes (direct), and classes that hold this class as a member variable (which member, its type, and whether it is composition, aggregation or association).
  These are searched across the whole project, regardless of the diagram's scope (levels, 40 classes).
- Created at: lines that write `new Foo` / `make_unique<Foo>` / `make_shared<Foo>`.
- Used in: the number of places that write it as a type, and the functions containing them (top 30 by count). Places that use it as a member variable type are shown as "Foo (member variable type)".
  Uses inside the class's own member functions and in inheritance specifiers are not counted.
- Member variables and member functions: all of them, even if the diagram shows fewer.
- Click a class name to redraw the diagram centered on it (it stays the center when you change the scope). Click a location to go to the code.

### Line descriptions

Hover over a line (or its label) to highlight only that line and the classes at both ends, and show a description. Double-click to go to the code.

- Inheritance: which inheritance it is (public / protected / private, virtual) and what that means. Goes to where `: public Base` is written.
- Composition, aggregation, association: which member variable, its type and location, and the lifetime implied by the type (value, `unique_ptr`, `shared_ptr`, `weak_ptr`, `ComPtr`, reference, raw pointer). Goes to the member variable declaration.
- Dependency: the functions and lines that use it (up to 8 lines). Goes to the first line.
- Call graph lines: the calling lines (up to 8). Goes to the first line. For the dashed virtual function lines, which class of object leads there.

## Call graph (Call tab)

Centered on the function at the cursor, shows "functions that call this function" above and "functions this function calls" below.
The cursor can be on the function name, on a call (the called function becomes the center), or inside the function.

- Scope: the whole project (as far as the index is built). Choose how many levels of callers and callees to follow (default 2). Up to 40 functions in total (can be raised to 80 or 150).
  Within the same level, callers are added first (so that callers are not cut off by the limit even for functions like `Update` that call dozens of others).
- Arrows: caller → callee. `×3` means it is called from 3 places inside the same function.
- Virtual functions: `entity->Update()` as written is a call to `Entity::Update`, but at run time it goes to a derived class's function.
  With "Follow targets" (default), `Entity::Update` is connected with purple dashed lines to the overriding `Player::Update` and `Enemy::Update`.
  When following callers, the reverse: `Entity::Update` is placed above `Player::Update` and its callers follow (so you can see where it comes from even if nothing calls `Player::Update` directly).
- Hide trivial functions (default): operators (`operator+`, etc.) and functions of 3 lines or fewer that call no other functions (getters, setters, etc.) are not shown.
  Short functions that call something are kept (hiding them would break the flow). The center function is never hidden.
- Inside the boxes: the name (parameter types too, only when two functions share the name), the location of the definition, `virtual` / `pure virtual` / `recursive`.
  Functions whose definition is not in the project (engine libraries, etc.) show the declaration location with "(declaration)".
  `↓ n more` / `↑ n more` is the number of targets not followed because of the levels or the limit.
- Not shown: calls through function pointers, `std::function` or lambdas (the target is not written in the code),
  functions from system headers such as the standard library, implicit constructors and destructors.

### Change diagram

Draws a call graph of the functions changed in the git diff and their surroundings (callers and callees). Use it before committing to see "what I changed and what it affects", or when asking for a review.

How to use: press "Change diagram" on the right of the "Call" tab (the cursor position does not matter; the solution must be inside a git repository and the index must be built).
Choose what to compare with in the box next to it.

| Compare with | Contents |
|---|---|
| Uncommitted changes (default) | `git diff HEAD` (including staged changes) and new .cpp/.h files not yet in git |
| Since the last commit | `git diff HEAD~1` (the last commit and uncommitted changes) |
| Since 3 commits ago | `git diff HEAD~3` |

- Boxes: thick orange frame = changed function ("n lines changed"), thick green frame = newly added function (lines added from the start to the end of the function), normal frame = functions that call or are called by the changed functions.
- How many surrounding levels: the larger of "Callers" and "Callees" (up to 2; with "Hide", only the changed functions). Up to 80 functions in total (when there are more, functions with more changed lines come first).
- Changes outside functions (declarations in headers, member variables, `#include`, etc.) and the list of changed functions go to "Mitori" in the Output window (`[Change diagram]`).
- Deleted functions are not shown (they are not in the current code). Which function a changed line belongs to is decided from the function ranges in the index, so changes in .cpp files not yet indexed count as "outside functions".
- It only runs when you press the button. It calls `git diff` once and does not reanalyze with clang.

### Structure chart

A structure chart from `WinMain` (`main`) downward, listing called functions level by level. The call graph is centered on the function at the cursor; this one shows the whole program on one page as "how functionality is divided" (for presentations, handovers, or as a map of an unfamiliar project).

How to use: press "Structure chart" in the "Call" tab (the cursor position does not matter; the index must be built).
Write a function name like `Game::Run` or `GameScene::Update` in the box next to it to start from there (if empty, `wWinMain`, `WinMain` and `main` are searched in that order).

- Levels = "Callees" on the left, trivial functions = "Trivial functions", limit = "Limit" (never less than 60).
- Numbers on lines = the call order inside that function (in the order written). `↻` = inside a loop, `◇` = inside an if, switch, etc. (not called every time).
- A function called from several places is still one box (a shared component). Lines back to a calling function (recursion) are not drawn.
- Boxes on the bottom level that call further functions show "↓ n more". To look from there, write its name in the box and press the button.
- Built from the index only (no reanalysis with clang). Virtual function targets (overrides in derived classes) are not followed (calls are taken as written).

## Sequence and communication diagrams (Sequence tab)

Draws which object calls what, in which order, inside the function at the cursor. Use it to see "what happens in which order in one frame of `GameScene::Update`".
A call graph only shows who calls whom, without order. This one shows the call order and the target objects.

How to use: put the cursor inside a function (or on its name) and press "Sequence diagram" at the top. Changing the levels, trivial functions or limit redraws the same function.

| Setting | Contents |
|---|---|
| Diagram | Sequence diagram / Communication diagram (the same content drawn with objects = boxes and lines = numbered calls; calls between the same two objects are merged into one line) |
| Levels | How many levels into called functions to follow (default 2; 1 level = only calls inside this function) |
| Trivial functions | Hide operators and functions of 3 lines or fewer that call no other functions (getters, setters, etc.) (default) |
| Limit | Number of arrows (default 150). Cut off when exceeded |

Reading a sequence diagram:

- Horizontal = objects (vertical dashed lifelines). Headers are "name : type", like `player_ : Player`. The leftmost is the object of the drawn function (`this`).
  Objects are separated by the name used in the calling line (`player_->`, `enemies_[i].`, `this->`). Members inside called functions continue the name, like `player_.snow_`.
  Calls on statics or return values, like `Audio::GetInstance()`, go to a "type only" lifeline; functions that belong to no class go to a "(function)" lifeline.
- Vertical = call order (top to bottom). Arrow labels are `number functionName()`. Numbers like `1` and `1.2` (the 2nd call inside the function called at 1) show which call it is inside.
- `↻` = inside a loop (called many times), `[Condition]` (orange arrow) = inside an if, switch, etc. (not called every time), `▸` = not followed inside (level limit, recursion).
- Blue bands on lifelines = while that function is running (activation). Calling your own member function draws an arrow folding back to the right and a slightly offset band.
- Hover over an arrow to see the calling line and file; double-click to go to that line. Ctrl + wheel to zoom, "100%" to reset.
- The buttons below export it: Mermaid (`sequenceDiagram`; paste into GitHub, etc. to render it), image, save (PNG, Markdown, Mermaid).

Limitations:

- Run-time values are not considered. The same object referred to by different names gets separate lifelines (a pointer passed elsewhere, something stored in a local variable).
- Virtual functions are followed into the function as written (`Entity::Update`). Function pointers, `std::function`, code inside lambdas, the standard library and DirectX functions are not shown.
- The if and loop marks come from the index. If the current file is unsaved and lines have shifted, they may be missing.

## Flowchart and complexity (Flow tab)

Draws the flow of the function at the cursor. The cursor can be anywhere inside the function (even on a function it calls, the outer function is drawn).
On a declaration, it is drawn only if the definition can be read from this file.

- Boxes: rounded = start (function name and parameters), end, `return`, `throw` (orange); hexagon = branch; rectangle = a run of statements without branches.
  Branches are not diamonds because long conditions would need a diamond twice as wide and tall to fit the text.
- Branches: `if` is "yes / no"; `for`, `while` and range `for` are "repeat / done" (the line from the end of the body back to the condition is the loop);
  `do-while` has the condition after the body; `switch` has a line per `case` value (without `break`, a fall-through line to the next `case`);
  `try` is "normal / catch (…)" (which line throws is not drawn).
- `break` / `continue` are not boxes; they appear as line labels ("yes, break", etc.) and destinations. `goto` draws a line to the label's box.
- Statements: with "Merge" (default), a run of statements without branches goes into one rectangle, up to 8 lines. With "One per statement", one box per statement.
  Long statements are cut at 70 characters; the full text is in the box's tooltip. Double-click a box to go to that line.
- Functions with more than 400 boxes are not drawn (they would be unreadable). Only the complexity is shown.
- The contents of lambdas are shown only as one line of their statement; their inner flow is not drawn.

The list on the right shows the complexity of the functions whose bodies are written in the file (most complex first). Double-click a row to show that function's flowchart.

- Complexity: cyclomatic complexity (McCabe) = 1 + number of branches. Counted: `if`, `for`, `while`, `do`, range `for`, `case` (not `default`), `catch`, `?:`, `&&`, `||`.
  A rough count of paths through the function, and the minimum number of tests needed to try every path. Branches inside lambdas count toward the outer function.
- Guide: 1–10 simple / 11–20 somewhat complex / 21–50 complex (orange) / 51+ very complex (red).
- Nesting: maximum depth of `if`, loops, `switch` and `try`. `else if` does not add depth. Lines: from the body's `{` to `}` (including blank lines and comments).

### N-S chart

Draws the same function as an N-S chart (Nassi–Shneiderman structured chart). Set "Diagram:" at the top to "N-S chart" (it is built together with the flowchart, so switching is instant).

- Processing = rectangle (a run of statements without branches is merged according to the "Statements:" setting).
- if = an inverted triangle with the condition on top; below, the left column is "yes" and the right column is "no". Without else, the right side is "(none)".
- Loops (`for`, `while`, range `for`) = `↻ condition` on top, with the body to the right of the left band. `do-while` has the condition below the body.
- switch = a diagonal line with the condition, and a column per case below. When a case falls through without `break`, the end of the column says "↓ to next case".
- `return`, `break`, `continue`, `throw` = an orange `⏎` box (an N-S chart cannot draw jump destinations as lines, so how it exits is written as text).
- `try` = the try body to the right of a band, with a band per catch below.
- Hover over a box to see the original statement; double-click to go to that line. When the debugger stops, the innermost box containing the stopped line turns yellow.
- Ctrl + wheel to zoom. Export with "Copy image" or "Save…" (PNG) (Mermaid has no N-S chart syntax, so it cannot be exported as Mermaid).

## #include graph (#include tab)

Files the current file `#include`s (below) and files that `#include` the current file (above).

- Below comes from the current analysis (including unsaved changes); above comes from the project index (not shown before the index is built).
  Choose the levels with "Includes:" (below, default 1) and "Included by:" (above, default 2). "Limit" is the number of boxes (default 80).
- `#include`s skipped the second time by `#pragma once` are still drawn if written (it looks at the `#include` lines themselves).
- System headers (`<vector>`, `<Windows.h>`, etc.) are gray ellipses and are not followed inside. They can also be hidden.
  Engine headers (folders added with `/I`) are not system headers, so they are followed.
- Inside the boxes: `#include n` = number of files that file `#include`s directly. `Read by n .cpp` = number of .cpp files that read the header (even indirectly).
  That is the number of .cpp files recompiled when the header changes, so the bigger it is, the more expensive a change is.
- Top line: the number of files read when compiling this file (all, including system headers, and the rest).
- Hover over a line to see the `#include` line; double-click to go there. Double-click a file to open it.
- Folder names are added only when two files share a name.

### Folder dependencies

`#include`s grouped by the folder each file is in. Use it to check that the direction of dependencies between folders you split (engine and game, shared components and scenes) is intact (for example, the engine side does not `#include` the game side).

How to use: press "Folder dependencies" in the "#include" tab (the cursor position does not matter; the index must be built).

- Folders are counted from the .sln folder and split down to the number of levels in the box next to it (1 level = `Engine`, `Game`; 2 levels = `Engine/Graphics`, `Engine/Audio`). Files directly in the .sln folder are "(top level)".
- Folders that split headers into `include` and sources into `src` (`Engine/include/3d` and `Engine/src/3d`) become one group, `Engine/3d` (levels are counted after merging).
  Otherwise every group appears twice, the thickest lines are just ".cpp reads its own header", and the layering gets buried.
  They are merged only when the same folder has both `include` (`inc`, `includes`) and `src` (`source`, `sources`). The top line says when this happened.
- "Outside folders too": also shows folders outside the .sln folder (`External`, an engine, etc.) as "Outside: …".
- Boxes = folder and number of files (hover over a box for the file names). Numbers on lines = number of `#include` lines from that folder to that folder.
  Hover over a line to see which file and line each `#include` is (up to 6).
- Folders that `#include` each other (`⇄`) and cycles of three or more folders get an orange frame and are written to "Mitori" in the Output window (`[Folder dependencies]`).
- `#include`s within the same folder and system headers are not counted. Built only from the `#include` lines in the index.

## State diagram (States tab)

Turns code that switches states through an enum variable, like `switch (state_) { case State::kIdle: … }` and `state_ = State::kJump;`,
into a diagram with states as boxes and transitions as arrows. Arrows are labeled with the condition of the transition (the surrounding `if` condition).

How to use:

1. Open a .cpp that switches states (`Player.cpp`, `Boss.cpp`, `GameScene.cpp`, etc.) and press "State diagram" at the top.
   If the cursor is on the enum name, a state (`kJump`), the state variable (`state_`) or inside the `switch`, that enum is drawn.
   Otherwise the enum with the most transitions in the file is drawn.
2. Switch to another enum with "enum:" (when one file has several sets of states, like `Behavior` and the attack phases `RushAttack`).
   "n transitions, n switches" in the list is the number of transitions and `switch`es found in that file.
3. Hover over an arrow to see the full condition and the function and line that write the transition. Double-click to go to that line. Double-click a state box to go to the enum declaration.
4. The list below shows issues (table below). Select a row to move to that state in the diagram; double-click to go to the code.

Boxes:

| Box | Meaning |
|---|---|
| Rounded | A state (enum value). Marker values like `kUnknown`, `None`, `Count`, `Max`, `Num`, and values not used in the file are not shown |
| Ellipse "Start" | The initial state. From assignments in functions whose names contain constructor, `Initialize`, `Init`, `Reset` or `Setup`, and from member initializers (`State state_ = State::kIdle;`). The line is labeled with the function |
| Rectangle "function()" | A function that transitions outside the state cases (`OnCollision` for collisions, `OnDamage` for damage, etc.; transitions that can happen from any state). Transitions inside a lambda are "function() lambda" |
| Rectangle "(other than A)" | Transitions inside `if (state_ != A)` or the `switch`'s `default`. Can happen from any state other than A |
| Hexagon "function()" | The next state is decided by a function returning the enum, like `behaviorRequest_ = BehaviorLottery();`. Dashed lines lead to the states written inside that function (candidates). Which one it becomes is decided at run time |
| Orange frame | A state with a warning |

Code recognized as a transition:

- Assignments to member or global variables: `state_ = State::kJump;`, assignment to a `std::optional`, `request_ = State::kJump;`,
  `state_ = speed > 0 ? State::kRun : State::kIdle;` (both, with the condition and "!(condition)"), constructor initializers `: state_(State::kIdle)`.
  Assignments to "previous state" variables like `preState_`, `prevBehavior_`, `lastState` are not counted. Neither are assignments to local variables inside functions.
- Passing a state to a function whose name contains change, request, set, transition, switch, goto, next, enter or push: `ChangeState(State::kIdle)`, `RequestBehavior(Behavior::kRush)`.
- Variable-to-variable assignments like `state_ = request_.value();` are not counted (assignments to the request variable are taken as transitions).

How the source state of a transition is decided (in this order):

1. The `case State::kFall:` surrounding the assignment (including `case A: case B:` lists and fall-through without `break`), `if (state_ == State::kFall)`,
   `if ((state_ == A || state_ == B) && …)`, after `if (state_ != A) return;`, and the `else` side.
2. If nothing surrounds it, where the function is called inside a `case` (transitions inside `RushUpdate` in `case Behavior::kRush: RushUpdate(); break;` are from `kRush`).
   This is propagated through further calls.
3. If it is not called from any state: "Start" if the function name looks like initialization, otherwise the function's rectangle.

Arrow conditions: the conditions of the `if`s surrounding the assignment joined with `&&` (`case`s and `if`s on the same enum are the source state, so they are left out; `case`s on other enums are included, as in "rushAttack is Rush").
Cut at 48 characters; the full text is in the line's tooltip. If the same transition is written in several places, "×n". Transitions back to the same state are not drawn as lines; the box shows "↺ to itself n".

Issues (list below; ! is a warning, • is info):

| Mark | Contents |
|---|---|
| ! | A state not reached from anywhere (there is a `case`, but nothing in this file transitions to it). If the index is available and another .cpp uses that state, it becomes • (info) and shows where |
| ! | A transition target that has no `case` in any `switch` (nothing happens while in that state). • if there is a `default` |
| ! | Two transitions from the same state on the same condition (if both run in the same frame, only the one written later takes effect) |
| • | A state with no transition out (if the name looks like death or clear, "looks correct as a final state") |
| • | States not used in this file, or the initial state not found |
| • | Lines in other .cpp files that assign that state (from the index; not included in the diagram) |

With the debugger:

- With "Show the current state at a stop" on (default), when the debugger stops it reads the state variable (the one being switched on) once and outlines the current state's box in yellow.
  The top line shows "Current state: kRush (this->behavior_)". It tries `this->variable`, `variable` and `Class::variable` in that order, whichever is visible from the stopped function.
- States at earlier stops remain as numbers at the top left of the boxes (which stop it was; the last 3). After stepping or passing breakpoints a few times, you can see how the state moved.
- It does nothing while running (it reads only one or a few expressions at a stop). The marks disappear when debugging ends.

Rules and limitations:

- Only transitions written in the functions of the current file are drawn. Designs that split states into classes (the State pattern swapping a `std::unique_ptr<IState>`) are not drawn.
- Transitions that change the state variable through a pointer or reference, or inside functions called through function pointers or `std::function`, have an unknown source state (they become function rectangles).
- "Same condition" is decided by whether the condition text is the same, as when `if (input.Jump())` appears in two places (conditions that mean the same but are written differently count as different).

## Exporting diagrams (all diagrams)

Export with the buttons below a diagram.

- "Copy Mermaid": copies Mermaid (a text-based diagram) wrapped in ```` ```mermaid ````. Pasting it into GitHub, Notion, Obsidian, the VS Code preview, etc. renders the diagram.
  Class diagrams become Mermaid `classDiagram`; call graphs, flowcharts, #include graphs, state diagrams and object diagrams become `flowchart`
  (object diagrams include the value rows inside boxes; candidate lines in state diagrams and weak_ptr are dashed). The layout is decided by the Mermaid renderer you paste into, so it will not look the same as in Mitori.
- "Copy image": copies the whole diagram as an image (the whole diagram regardless of zoom and scroll, at twice the screen resolution), in the current theme's colors.
- "Save…": the format is chosen by the extension. `.png` = image, `.md` = heading + Mermaid, `.mmd` = Mermaid text only.

## Virtual functions and memory layout (Virtual functions and layout tab)

Inspects the class at the cursor. The cursor can be on the class name, inside a member function, or on a virtual function's name (then that row is selected).

Virtual functions (override list):

- One row per virtual function visible from this class, including inherited ones (the same unit as a slot in the virtual function table).
- "In this class": Added (first made virtual in this class) / Overrides / Inherited (the base implementation as is) / Not implemented (still pure virtual).
- "Implementation called": the class whose function runs when called on an object of this class.
- Below each function's row, the derived classes that override it follow (scope: the project-wide index; before it is built, this file and the headers it #includes).
- Base classes from system headers (`IUnknown`, etc.) are followed too. Destructors have a different name per class, so they are merged into one row.
- Warnings (at the top of the tab, and as `warning:` in the Output window):
  - A class with virtual functions and derived classes whose destructor is public but not virtual (deleting through a base pointer does not call the derived destructor).
  - A function with the same name as a base virtual function that does not override it because the parameters or const differ.
  - An override without `override` written (the row turns orange).

Memory layout:

- Shows what sits at which byte offset, as a table and as bands (width proportional to bytes). Contents of base classes and unnamed unions / structs are indented below.
- Values are computed by clang-cl (the same rules as MSVC), so they match the layout in an exe built with MSVC.
- clang does not report hidden pointers added by the compiler, so they are named by inference from gaps:
  one pointer at the start of a class with virtual functions → `vfptr`; before the first member of a class with virtual bases → `vbptr`; anything else → gap (padding).
- If ordering member variables from the largest type down would make the class smaller, that size is shown too (not for classes with bit fields, unnamed unions or virtual bases).
- Click a band to select its row in the table. Double-click a row to go to the code. Colors: bold = base or contents, orange italic = gap, purple italic = pointer added by the compiler.
- A template itself (`template<class T> class Foo`) has no fixed size, so it cannot be shown.

## Project-wide index

A survey that lets Track, Class diagram and the "derived classes that override" in Virtual functions search the whole solution, not just the open file.
Its state is shown at the very top of the tool window (`Index: building 12 / 40 files`, etc.).

- When it is built: when a solution is opened, and when projects or .cpp files are added, removed or renamed (once, after waiting 3 seconds to batch changes).
  When a file is saved, only that file and the .cpp files that #include it are rebuilt.
  After switching configurations (Debug / Release), press "Re-collect index".
- Cost: built one file at a time inside the analysis server, on a lower-priority thread. It yields after each file, so analysis at the cursor waits at most one file.
  **It pauses while debugging (while the game runs or is stopped at a break)** and resumes where it left off when debugging ends.
- What it records: `#include`s (the upper part of the #include graph), symbol references (Track, Call graph, how classes are used), classes (Class diagram, Virtual functions, detail pane; including sizes and where inheritance and members are written), function names and definition locations (Call graph),
  new, delete, where pointers go and file-name-like strings (Issues),
  calls to D3D12, memcpy and network functions and the assignments around them (Rendering, Memory and Network issues).
- Target: .cpp files of each C++ project that are not excluded from the build (settings are read from the .vcxproj of the current configuration).
  Headers are examined once, in the first .cpp that reads them (the same header is not counted again per .cpp).
- Stored in: `%LOCALAPPDATA%\Mitori\Index\<solution name>-xxxx.json.gz`. Next time, files whose arguments and #included files have the same timestamps are not reanalyzed.
  Deleting it is harmless (it is just rebuilt).
- How results are combined: the open file and the headers it #includes use results analyzed from the current editor contents (including unsaved changes);
  other files use the index. So unsaved changes in other files are not in the index until you save them.

## Execution position on the flowchart (Flow tab)

<!-- IMAGE: docs/images/debug-flowchart.en.png (shot list in docs/images/README.md). Remove the comment markers once the file exists.
![Flowchart with the current stop highlighted](docs/images/debug-flowchart.en.png)
-->

When the debugger stops, the box where execution is stopped gets a yellow frame and ▶. At each stop, the circled number at the top left of a box records which stop in this function landed there (the path taken).

- If it stops inside the function of the current flowchart, only the marker moves, without redrawing.
- If it stops in another function, that function's flowchart is drawn only when "Draw the stopped function" is on and the "Flow" tab is open (no analysis happens while you are not looking).
- Stopped line → box: the last box that starts at or before that line. Even on the 2nd or later line of a merged rectangle, the same rectangle is marked.
- When execution resumes, the marker stays as a dashed frame (the last stop). It disappears when debugging ends.
- It does nothing while the game is running (it only runs when execution stops).

## Condition checks (Condition tab)

Register conditions that should hold (`hp_ >= 0`, `player_ != nullptr`, etc.); they are evaluated every time a breakpoint or step stops, and you are notified when one breaks.

How to use: write an expression in "Condition:" and press Enter (or "Add"). You can register them even when not debugging. Then stop at breakpoints and step as usual.

- Columns: state (○ holds / × broken / – not visible here / Not yet (never evaluated)), condition, times broken, last evaluated at, broken between (last).
- "Reset counts": clears the break counts and ranges (keeps the conditions). "Delete": removes the selected condition.

- Notifications: the tab header becomes "Condition ×n", the VS status bar, the Output window (Mitori), and "Broken / Holds" rows in the "History" tab. The tab is not switched automatically.
- Broken between: the place where it last held and the place where it was found broken. It broke during the execution in between.
  To narrow it down, add a breakpoint in between, or use "Record values at write sites" on the variables involved (the "History" tab shows which line changed them).
- Conditions not visible at the stop (members of other classes, etc.) are "not visible here". The previous result is kept.
- Conditions containing assignments (`=`, `+=`, etc.), `++` or `--` cannot be registered (they would change values every time they are evaluated). Function calls are allowed, but they run at every stop.
- Up to 10. They are evaluated only at stops, so there is no cost while running. Double-click a row to go to where it was last found broken.

## Current values (Track tab, class diagram detail pane)

While stopped, values are visible without typing expressions into the Watch window.

- "Track" tab: the current value of the tracked variable at the top. The "Current value" column of the list covers only rows inside the stopped function (the value of the expression read or written on that row, like `p.hp`, before that row runs).
  Rows in other functions are left empty (it would not be the value when that row ran; use "Record values at write sites" for that).
- Class diagram detail pane: if stopped in a member function of that class, the current values follow the member variables (`this->name`, and `Class::name` for statics).
- Evaluated only at stops, up to 40. Expressions containing function calls are not evaluated. Values disappear when execution resumes.

## Shader buffers vs. C++ structs (GPU tab)

<!-- IMAGE: docs/images/gpu-layout.en.png (shot list in docs/images/README.md). Remove the comment markers once the file exists.
![cbuffer vs. C++ struct layout](docs/images/gpu-layout.en.png)
-->

How to use: press "Compare with shaders" in the "GPU" tab (the index must be built). The upper list shows the buffers; the lower list compares the selected buffer member by member.

- Upper list: state (× Mismatched n / ! Warning / ○ Match / – Unpaired / ? Unreadable), shader buffer, location ("n more" is the number of copies with the same contents), C++ struct, result (the first problem).
  Problems come first. "Problem rows only" shows only mismatched and unreadable ones. Double-click to go to that declaration in the shader.
- Lower list: state, offset (bytes), register (`c2.w` = the 4th component of the 2nd 16 bytes), HLSL, C++ (the member at the same offset), description. Double-click to go to the HLSL declaration.
- "C++ struct to compare": choose again from the candidates (by similarity). "Go to C++ definition" opens the struct definition.
- Top line: counts of mismatched, matched and unpaired. Hover over it to see where shaders were read and the number of C++ candidates.

How it works: it reads every `.hlsl` / `.hlsli` under the solution folder and, for each `cbuffer`, `ConstantBuffer<T>` and `StructuredBuffer<T>`,
compares "what sits at which byte offset" with the corresponding C++ struct. If they are misaligned, the shader reads another member's value (no error; the image is just wrong).

- HLSL layout:
  - Constant buffers (`cbuffer`, `ConstantBuffer<T>`) are laid out in 16-byte slots (registers c0, c1, …).
    - Scalars and vectors that would cross a slot boundary move to the next slot. A `float3` after a `float3` starts at byte 16 (byte 12 in C++).
    - Structs, arrays and matrices always start at the beginning of a slot. Each array element starts at the beginning of a slot (`float a[4]` is every 16 bytes).
    - `bool` is 4 bytes (1 byte in C++).
  - `StructuredBuffer` is packed like C (`float3` is 12 bytes). If one element's size differs from `sizeof`, the 2nd and later elements are misaligned.
  - Supports `packoffset`, `row_major` / `column_major`, `#pragma pack_matrix`, and array sizes from `static const int N` / `#define N`.
    Both branches of `#if` are read. `half` and similar are 4 bytes (`-enable-16bit-types` is not considered).
- The matching C++ struct is chosen from the "structs made only of numbers" in the project index, by similarity of member and type names (not by whether the layout matches, so that misaligned pairs are found).
  If the wrong one was picked, choose again in "C++ struct to compare" below. Data sent by `memcpy` from a float array ends up "Unpaired".
- Row meanings: ○ Match / × Mismatch (at a different offset in C++) / × Type (same offset, different type or size) / × Missing / Padding (a C++ pad filling a gap in HLSL) /
  ! Not read (a C++ member sitting in an HLSL gap) / ! Column-major matrix (rows and columns are swapped unless transposed before sending).
  The first mismatch is annotated with a likely cause (16-byte slots, arrays every 16 bytes, padding only in C++).
- It only runs when you press the button. Shaders are only read as text, C++ comes from the index (no reanalysis with clang). Copies with the same contents (shaders in output folders, etc.) are merged.

### Values at the stop (constant buffer contents)

While stopped in the debugger, finds a variable of the selected buffer's C++ struct and lists "C++ value" and "Value read by GPU" in the lower list.
For a misaligned buffer, the numbers show which values the shader actually receives (part of a matrix in a color, etc.).

1. Stop at a breakpoint (in a function where a variable of the struct is visible; for example, after `Map` or after writing values).
2. Select a buffer in the upper list and press "Read values at the stop".
3. It searches local variables and members of `*this` (2 levels deep) for a variable whose type name equals the C++ struct (for pointers, what they point to), puts it in the box next to it and reads it.
   If none is found, or to read another variable, write an expression in the box (`*materialData_`, `object.transform`, etc.; the same syntax as Watch) and press again.

- C++ value: the value of the member on that row (`(expression).color`).
- Value read by GPU: the bytes at "offset" from the start of the struct, read as the HLSL type (`float4` as `float[4]`, `float4x4` as `float[16]`, `int`, `uint` and `bool` as 4-byte integers).
  Offsets beyond `sizeof` show "outside the C++ struct" (the GPU reads garbage or 0 after the data sent).
- Rows where the two differ turn red. This reads the C++ memory before sending at the HLSL offsets; it is not the value that actually reached the GPU (values changed after copying are not known).
- The GPU side is not read for `half` and `min16float` rows. It reads only when you press the button (the game stays stopped).

## Buffer contents (Buffer tab)

While stopped in the debugger, reads the contents of sequences of numbers such as vertices, indices and StructuredBuffers, and shows them as a table and a wireframe.
Without expanding elements one by one in the Watch window, you can immediately spot NaNs, zero rows and odd normals among thousands of vertices.

1. Stop at a breakpoint (where the variable you want is visible, such as after Map or after writing vertices).
2. Enter an expression in "Expression:" (the same syntax as Watch). If unsure, "Find candidates" searches local variables and members of this for pointers, vectors and arrays and puts them in the box's candidates (▼).
   - `vertexData` (pointer to mapped memory), `modelData.vertices` (`std::vector`), `instanceData_`, `vertices` (array)
   - For `void*`, add a type, like `(VertexData*)mapped`.
3. "Count:" can be empty (vectors and arrays use their size; pointers are read to the end of the memory region, dropping trailing all-zero rows). If you know the count, enter it to read exactly that many.
4. (Optional) Put a sequence of triangle indices (`indexData`, `modelData.indices`) in "Indices:" to draw lines in that shape and check for out-of-range indices and zero-area triangles. If empty, vertices are taken 3 at a time in order.
5. Press "Read". The table appears on the left and the wireframe on the right.

- Table: one row per element, one column per number in the struct's members (`position.x`, `texcoord.y`, `normal.z`, etc.; nested structs, arrays and `XMVECTOR` are expanded too).
  "Marked rows only" shows only rows with × ! •. Selecting a row circles that vertex in blue in the picture.
- Picture: drag to rotate, wheel to zoom, click to select the nearest vertex (the table moves to that row). "View:" switches between angled, front, top and side.
  Red lines = broken triangles (zero area, out-of-range indices), orange dots = vertices marked × or !. Positions come from member names (position, pos, vertex) or the first three floats.

| Mark | Meaning |
|---|---|
| × | NaN or infinity, or a normal of length 0 |
| ! | The whole row is zero (not written, or the count is too large), or the normal (normal, nor) length is not 1 (not normalized, or after multiplying by a matrix) |
| • | UV (uv, texcoord) or color outside 0 to 1 (correct for tiling or HDR), or a vertex of a zero-area triangle |

Index checks (shown above the table): indices beyond the vertex count (×), a count that is not a multiple of 3 (!), zero-area triangles (!; the same vertex used twice, or three points on a line).

How it works and limitations:

- The debugger is asked only for the type, size (`sizeof`) and member offsets (a few dozen times). The contents are read in bulk from the game's memory with `ReadProcessMemory`, so even 10,000 vertices read instantly. The contents are never changed.
- Only memory visible from the CPU can be read (mapped upload heaps, vectors, arrays). GPU-only memory (resources in a DEFAULT heap) cannot be read; read the original data on the CPU side.
- Up to 65,536 elements and 64 MB at a time. Up to 64 number columns. Pointer members and enums are not made into columns.
- It reads only when you press "Read", not at every stop.

## Pipeline vs. shaders (Pipeline tab)

<!-- IMAGE: docs/images/pipeline.en.png (shot list in docs/images/README.md). Remove the comment markers once the file exists.
![Cross-check results per PSO](docs/images/pipeline.en.png)
-->

For each place that calls `CreateGraphicsPipelineState`, cross-checks the settings built in C++ against the shaders used there.
When these do not match, PSO creation fails (the debug layer reports it, but not which line is wrong), or the image is black, empty or distorted.

How to use:

1. Press "Check pipeline" (the project index must be built).
2. Upper list: one row per pipeline. State (× n = number of mismatches, ! n = number of warnings, ○ OK, ? unreadable), creating function, shaders, root signature variable, result (the first problem).
   Mismatches come first. Double-click a row to go to the `CreateGraphicsPipelineState` line.
3. Lower list: the contents of the selected pipeline. State (× / ! / ? / ○), item, C++, shader, description.
   Double-click a row to go to the C++ side (or the shader side if there is none). "Go to C++" and "Go to shader" open each side.
   "Problem rows only" hides ○ rows.

What is checked (the "Item" column of the lower list):

| Item | What it looks at | Examples of × |
|---|---|---|
| Root signature | For each root parameter in order, which resource of which shader uses it. Whether every register a shader uses (b, t, u, s and space) is covered by a root parameter or static sampler visible to that shader (ShaderVisibility) | b1 is missing ("the closest is [0] b0"), a PIXEL texture in a VERTEX table, a texture placed in a root SRV, two parameters with the same register, using an input layout without `ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT`, a stage with `DENY_…_SHADER_ROOT_ACCESS` using it |
| Vertex input | For each vertex shader input (semantic), the input layout element, format and offset (+bytes) | `NORMAL0` is missing (says `NORMAL1` exists), the same semantic twice |
| Vertex struct | Offsets and sizes in the input layout against the members of the C++ vertex struct. The size of one vertex against `sizeof` | The format is 12 bytes but the member is 16, +12 lands in the middle of a member, sizes differ |
| VS → PS | Whether the previous stage (VS, and GS or DS if present) outputs each pixel shader input. Component counts and types | `TEXCOORD1` not output, reading 4 components when only 3 are output |
| Output | `NumRenderTargets` and `RTVFormats[i]` against `SV_Target i` of the pixel shader | `RTVFormats[1]` is UNKNOWN, writing float to a UINT format |
| Bound at draw time | For each `SetGraphicsRoot…(index, value)` in draw functions, the kind of root parameter at that index and the type (name, size) the shader receives there. The type of the buffer passed is the type of the pointer its resource was `Map`ped to | Passing a buffer holding `Material` to [1], which the shader receives as `TransformationMatrix` ("[0] receives `Material`"), passing to a table index with `SetGraphicsRootConstantBufferView`, an index not in the root parameters, more constants than `Num32BitValues` |
| Shader | Whether the shader file and entry function were found | (becomes ?) |

What becomes ! (works but deserves attention): root parameters no shader uses (often an index mix-up), elements the vertex shader does not use,
formats with too few components (receiving a float3 format as float4 gives w = 1; intended for positions), formats whose type differs from the shader's (bits reinterpreted),
`SV_Target`s not written, `SV_Target`s beyond `NumRenderTargets` (discarded), missing `register`, PS inputs ordered differently from VS outputs, mismatches with a vertex struct chosen by guess,
a buffer whose type name differs from the shader's and whose size also differs, and indices the shader uses that no draw function passes a value to.

"Bound at draw time" is for finding index mix-ups. When the kinds are the same (both CBVs, etc.), the debug layer says nothing and the result is just drawn with odd colors or shapes.

- It reads `SetGraphicsRootConstantBufferView` and similar calls in draw functions (functions of your own with the same name, like `SrvManager::SetGraphicsRootDescriptorTable`, are not read). Indices can be numbers, constants or enums.
- Which root signature is in effect is decided in this order (the result's description says how it was decided).
  1. `SetGraphicsRootSignature` in the same function.
  2. Following callers up to 4 levels, `SetGraphicsRootSignature` in functions called along that flow (up to 2 levels). For example, `main` calling `objectCommon.ApplyDrawSettings()` and then `object.Draw()`.
  3. If still undecided, the one whose indices and kinds match best (a guess; the descriptions of × and ! say "guessed"). On a tie, it is not checked.
- The type of the buffer passed is searched in this order.
  - If `x->GetGPUVirtualAddress()` is passed, the type of `data_` in `x->Map(0, nullptr, reinterpret_cast<void**>(&data_))`. A function of your own wrapping `Map` (`MapBuffer(x.Get(), (void**)&data_)`) also works.
  - Functions of your own that return an address, like `lights_->GetGpuAddress()`, are followed inside.
  - If wrapped in a template taking one type, like `ConstantBuffer<CameraData>`, that type.
- Type names are compared ignoring case, `_`, and decorations like `ConstBufferData`, `Data` and `CB` (`ConstBufferDataCamera` ↔ `CameraData` are the same).
  Even if the names differ, the same size (in 16-byte units) is ○.
- When what is passed cannot be determined (struct members, resources received as parameters), only the kind is checked.

How C++ is read:

- It reads values written to `D3D12_ROOT_PARAMETER`, `D3D12_DESCRIPTOR_RANGE`, `D3D12_STATIC_SAMPLER_DESC`, `D3D12_ROOT_SIGNATURE_DESC`, `D3D12_INPUT_ELEMENT_DESC` and
  `D3D12_GRAPHICS_PIPELINE_STATE_DESC`: the `x.a[1].b = value` form, `{ … }` initialization, and d3dx12.h's `InitAs…` such as `InitAsConstantBufferView`, `Init`, and the `CD3DX12_STATIC_SAMPLER_DESC` constructor.
- Values can be numbers, enums, strings and constant expressions (`constexpr` variables, `_countof`, numeric macros). Loops of the form `for (UINT i = 0; i < 3; ++i)` are unrolled. Both branches of an if are read top to bottom (later values win).
- The root signature contents are captured where `D3D12SerializeRootSignature` is called, the destination (x) from `IID_PPV_ARGS(&x)` of the following `CreateRootSignature`,
  and the PSO settings where `CreateGraphicsPipelineState` is called.
- Shaders are variables holding the result of a call that passes a `"….hlsl"` string (`Compile(L"Object3d.VS.hlsl", L"vs_6_0")`, etc.),
  connected to `vs_` in `pso.VS = { vs_->GetBufferPointer(), … }`. The entry function is `main` (or the name passed, as with `D3DCompileFromFile`).
- Root signatures, shaders and PSOs created in different functions are still connected through the same member variables (`rootSignature_`, `vertexShaderBlob_`) or global variables.
- The vertex struct is chosen from the number-only structs in the index whose name contains `Vertex`, by best match of offsets, sizes, member count and names (position ↔ POSITION).
  When the match is poor, it is only a guess and stays at !.

How shaders are read:

- .hlsl / .hlsli files under the solution folder (the same as the "GPU" tab; x64, Debug, Release and similar folders are skipped). The file whose path ends with the path written in the code, or else a file with the same name.
- `#include`d .hlsli files are read too. Registers are `register(…, spaceN)` on `cbuffer`, `ConstantBuffer<T>`, `Texture…`, `StructuredBuffer`, `RW…`, `SamplerState`, etc.
- Whether a resource is used is decided by whether its name appears in the entry function or the functions it calls (the compiler also drops unused registers; so even when everything is in one .hlsli and VS and PS use different parts, it is told per stage).
  For cbuffers, member names are checked.

What cannot be read (becomes "?" or does not appear):

- Root signatures written in the shader (`[RootSignature(...)]`), or `D3D12SerializeRootSignature` called in another function.
- Shader file names passed as variables or parameters (not written directly as strings).
- Setting structs received as function parameters and built there, or `CreateGraphicsPipelineState` called from a function of your own that wraps it (it appears as the one call inside).
- Compute shaders (`CreateComputePipelineState`) and mesh shaders (`CreatePipelineState` with a stream).
- `SetGraphicsRoot…` called with an index passed as a variable or parameter (wrapped in a function of your own that receives the index as a parameter). Such indices may show ! with "no place passes a value".

## Debug layer messages (D3D tab)

Collects `D3D12 ERROR` / `WARNING` / `CORRUPTION` and `DXGI ERROR` / `WARNING` from the Output window (Debug), adds a plain explanation, and links them to lines of code.
Debug layer messages do not say which line is wrong. This tab lists "what is happening and what to check" together with candidate lines.

How to use:

1. Debug with the debug layer on (`D3D12GetDebugInterface` → `EnableDebugLayer`).
2. With "Read at stops and at the end" on (default), the rest of the Output window is read when the debugger stops and when debugging ends.
   To look while running, press "Read now". "Clear" empties the list. Restarting debugging clears the previous run.
3. List: kind (× ERROR, ※ CORRUPTION, ! WARNING), count (identical messages are merged, ignoring differing addresses), function, summary (one line), location, message.
   Uncheck "Show warnings too" to show only errors. "D3D ×n" on the tab header is the number of kinds of errors.
4. Selecting a row shows an explanation (what is happening, what to check), the original message and candidate lines below. Double-click a candidate to go to that line. Double-clicking a row in the list goes to the first candidate.
5. For messages about the root signature, input layout, VS → PS, output formats, topology or unset root parameters,
   "Check in Pipeline tab" switches to the Pipeline tab and selects the PSO closest to the stop (or the first PSO with problems if unknown), checking first if not done yet.

Candidate lines (most reliable first):

| Candidate | How it is found |
|---|---|
| Caller at the stop | If the engine calls `ID3D12InfoQueue::SetBreakOnSeverity(…, TRUE)`, the debugger stops inside D3D12 at every error. Mitori then walks down the call stack and shows the first line inside the solution folder (your line that called the D3D12 function). It is also shown in the status bar and in "Mitori" in the Output window (double-click a `file(line,1):` line to go there) |
| Where the name 'xxx' was set | The line where the name in the message's `(0x…:'SwapChainBuffer0')` was set with `SetName(L"…")`. Unnamed objects do not appear |
| Where … is called | Lines in the .cpp / .h files under the solution folder that call the function chosen for each kind of message (`ResourceBarrier(` for barrier errors, `CreateGraphicsPipelineState(` for root signature errors) (up to 40 lines; external library folders are excluded) |

Messages with explanations: root signature vs. shader mismatches, VS to PS handoff, input layout, render target and depth formats, multisampling, topology,
unset root signature / PSO / root parameters / descriptor heaps / vertex and index buffers, descriptor ranges, more vertices than the buffer holds,
barrier StateBefore mismatches, duplicate barriers on the same resource, resource states, clear value mismatches, releasing while in use, allocator Reset, missing Close,
256-byte constant buffer alignment, heaps that cannot be mapped, views not matching resources, resource creation, swap chain settings, device removal.
Others get a one-line summary from their category (creation, execution, resource operations, etc.) and the function name.

Rules:

- It reads only at stops, at the end, and when "Read now" is pressed. It does nothing to the game (it reads only the Output window lines after the previous read; when there are many, only the last 20,000 lines).
- `Live …` lines (leak reports) are not read here (the "COM" tab reads them).
- The caller at the stop is known only when execution stopped through SetBreakOnSeverity. Otherwise, only the candidates found from names and function names are shown.

## Heavy per-frame work (Per frame tab)

Searches the index for work that is expensive to do every frame (creating GPU resources, compiling shaders, reading files, new, etc.) inside functions called every frame from the main loop.
It finds a common cause of "gets slower over time" and "memory keeps growing": recreating resources or models inside `Update` or `Draw`.

How to use:

1. Press "Find heavy per-frame work" (uses the index; it only runs when pressed).
2. List: state, when (every frame / conditional, inside a loop or not), kind, what is called, function, location, line. Double-click to go to that line.
3. Selecting a row shows an explanation and the call path from the main loop to that line (where each level calls the next, whether it is inside a condition or a loop). Double-click a row of the path to go to that call.
4. "Also show info (•)" also shows conditional new and OutputDebugString.

How the main loop is found: a loop whose body calls `PeekMessage`, `DispatchMessage` or `ProcessMessage` (excluding loops that only pump messages with `GetMessage` in the condition),
or a `while (true)` / `for (;;)` loop whose body calls both a function with `Update` and one with `Draw` (or `Render`) in its name.
If none is found, it starts from member functions named `Update`, `Draw`, `Render`, `Tick`, `PreDraw` or `PostDraw` (the top line says so).

Heavy work searched for:

| Kind | What is called |
|---|---|
| Creating GPU resources | `ID3D12Device` / `IDXGI…` `CreateCommittedResource`, `CreatePlacedResource`, `CreateHeap`, `CreateDescriptorHeap`, `CreateRootSignature`, `CreateGraphicsPipelineState`, `CreateCommandList`, `CreateFence`, `CreateSwapChain…` and so on, `D3D12CreateDevice`, `CreateDXGIFactory…`, `D3D12SerializeRootSignature`, DirectXTex `CreateTexture` |
| Compiling shaders | `D3DCompile…`, `DxcCreateInstance`, `IDxcCompiler…::Compile`, `IDxcUtils::LoadFile` |
| Reading files | `LoadFromWICFile`, `LoadFromDDSFile`, etc. (DirectXTex), `GenerateMipMaps`, `std::ifstream` / `ofstream` / `fstream`, `fopen`, `CreateFile…`, `mmioOpen`, Assimp `ReadFile`, etc. |
| Creating OS objects | `CreateEvent…`, `CreateThread`, `CreateWindowEx…` |
| Allocating memory | `new`, `std::make_unique`, `std::make_shared`, `malloc`, etc. |
| Debug output | `OutputDebugString…` (expensive each time while a debugger is attached, and it buries D3D12 messages) |

States:

| State | Meaning |
|---|---|
| × | Creates (reads) GPU resources, shaders, files or OS objects every frame, unconditionally |
| ! | Creates the above under a condition (fine if it is only the first time or skipped once loaded; check that the condition is not true every frame). Or does new / OutputDebugString every frame, unconditionally |
| • | Conditional new / OutputDebugString (only with "Also show info (•)") |

How "every frame" and "conditional" are told apart:

- If every call from the main loop to that line is outside conditions (if, switch, ?:, the right side of `&&` / `||`, inside a lambda), it is "every frame"; if even one is inside a condition, it is "conditional".
  If a line can be reached both ways, it is "every frame" and that path is shown. Conditions inside the main loop are counted from where the loop is entered.
- Lines after an exit on success, already-loaded or found, like `if (SUCCEEDED(hr)) return;`, `if (cache.contains(key)) return …;`, `if (loaded_) return;`, are "conditional"
  (conditions whose text contains SUCCEEDED, S_OK, find(, contains(, count(, end(), loaded, initialized, created, cache, exists().
  Checks that normally just pass, like `if (!ptr) return;`, are not counted. Neither is `if (ProcessMessage()) break;` in the main loop body.
- A for or while along the way makes it "loop" (runs many times per frame).
- Virtual function calls are also followed into the overriding functions of derived classes (`BaseScene::Update` → `GameScene::Update`).

Rules:

- Functions in external library folders (externals, external, thirdparty, vendor, imgui, DirectXTex, Jolt, assimp, etc.) and in `imgui*` / `d3dx12*` files are not read (no results for code you cannot fix).
- Calls through function pointers or `std::function` are not followed. Lambda bodies count as "conditional" within their function.
- The index storage format changed, so the index is rebuilt once the next time you open the solution.

## Issues (Issues tab)

<!-- IMAGE: docs/images/issues.en.png (shot list in docs/images/README.md). Remove the comment markers once the file exists.
![Results of Check](docs/images/issues.en.png)
-->

Finds places that work but are not great. It does not declare them wrong; it only shows the place and the reason, and **Mitori changes neither code nor files** (you decide whether and how to fix them).
Things ReSharper C++ or Visual Studio already cover (naming rules, unused variables, magic numbers, etc.) are not reported. Detailed rules are in `docs/smells-spec.md` (Japanese).

How to use:

1. Press "Check" while not debugging (it does not check while debugging, so the game is not slowed down). Missing deletes use the index, so press it after the index is built.
2. The upper list shows × Fix → ! Warning → Info, in that order. The checkboxes at the top filter by kind (delete, Rendering, Memory, Network, Loaded files, File names, Junk, Code, D3D12, Submission) and info.
3. Selecting a row shows the reason in the middle and the evidence below (where it was new'd, deleted, passed, read, the excluding .gitignore line, etc.).
4. Double-click to open code lines in the editor. Files and folders open in Explorer with the item selected.
5. Before submitting, "Submission zip…" creates a zip without build output and junk (see "Submission zip" below).
6. For items you know about and will not fix, right-click → "Don't show this item". "Also show hidden items" shows them again; right-click to restore.
   The list is kept in `%LOCALAPPDATA%\Mitori\Smells\<solution name>-xxxx.txt` (nothing is written to the project folder).

Marks:

| Mark | Meaning |
|---|---|
| × | Something will go wrong as is (a leak, it does not run on another PC, loading fails) |
| ! | Goes wrong depending on conditions, or Mitori cannot fully confirm it (including items marked "guess") |
| Info | Not a problem, but better avoided |

### Missing delete

Checks whether objects created with new (and return values of functions that hand over ownership) are deleted somewhere.

| Received in | × when |
|---|---|
| Member variable | No `delete variable` anywhere in the project (deleting in the destructor, Finalize, or anywhere in another class is fine) |
| Local variable | Neither deleted nor returned in the same function, and not passed to another variable, container or smart pointer |
| Global or static | No delete anywhere in the project |
| Container (`v.push_back(new T)`) | No place deletes the contents, like `for (T* p : v) { delete p; }` or `delete v[i]` |
| Not received (`new T();` alone) | Always × |

- Assignments are followed: deleting through another variable, as in `member_ = local;` or `T* p = member_; delete p;`, counts as "deleted".
- Ownership is considered handed over (not reported) when it is returned, passed to a `std::unique_ptr` / `std::shared_ptr` constructor or `reset`, or created with `std::make_unique`.
- Only passed as a function argument (`Adopt(p)`, `Adopt(new T)`): the callee might delete it, so !.
  However, functions starting with Set, Draw, Update, Initialize, etc., like `SetCamera(p)`, are considered borrowing, so it stays × even when passed.
- Created with `new[]` and deleted with `delete` (without `[]`), or created with `new` and deleted with `delete[]`: × (undefined behavior).
- Passing it to a function whose name contains Delete, Destroy, Free, etc. (`SafeDelete(p)`, etc.) counts as deleting.
- Functions that hand over ownership: when the definition is visible, ones that `return new …;` or return a local variable that was new'd.
  Library functions whose definitions are not visible (KamataEngine's `Sprite::Create`, `Model::Create`, etc.) are treated as handing over ownership by "guess" when they are static, their name starts with Create, and they return a pointer to their own class (the mark becomes !).
- Not reported: placement new, new into a `T*& out` parameter, overwriting on a second Initialize (new again without delete), and leaks when exiting through an exception.
- Difference from Visual Studio: C6014 of VS code analysis (/analyze) only looks at local variables within one function (and is off by default). Member variables, cross-function cases and containers are Mitori only.

### Loaded files

Collects file-name-like strings in the code (ending with an asset extension, starting with `resources/` etc., or containing `/`), plus `mtllib` in .obj, `map_Kd` etc. in .mtl, and `#include` in .hlsl, and checks them.
Relative paths are searched in the working directory (Project Properties > Debugging > Working Directory; the project folder by default), the project folder, and the folder of the file that writes them, in that order.
String arguments of the same call (`LoadObjFile("resources/obj", "multiMesh.obj")`) are also tried joined.

| Finds | Mark |
|---|---|
| The file does not exist (images, models, sounds, shaders, fonts; .txt, .json etc. are not reported because games may write them) | × |
| Absolute paths like `C:\` | × |
| A loaded file excluded by `.gitignore` and not in git (grouped per rule, with the excluding `.gitignore` line) | × |
| A file read by .obj / .mtl does not exist, or is an absolute path | × |
| Spaces in paths inside .obj / .mtl (reading with `s >> fileName` cuts them) | ! |
| A file #included by a shader does not exist | ! |
| Read with a name differing only in case (works on Windows, but is a different file in git and on other OSes) | Info |
| `\` used as a separator inside .mtl | Info |

The `.gitignore` check runs only when the project is inside a git repository (it calls `git check-ignore` and `git ls-files`).
A common case: `[Oo]bj/` in Visual Studio's `.gitignore` (meant for the build's obj folder) also excludes `resources/obj/` where the models are.

For names joined with a folder at run time (only `"uvChecker.png"` is written), files not found at that location are not reported as missing if a file with the same name exists anywhere in the project.

### File names

Looks at the names of files and folders under the project folder (the folder with the .vcxproj). Items in the same folder are merged into one.

| Finds | Mark |
|---|---|
| Japanese (non-ASCII characters) | Info. ! if the name is written in a plain string (not `L""` / `u8""`) (with `/utf-8` the string becomes UTF-8, while fopen and friends read it as ANSI, so they disagree) |
| Spaces | Info |
| Symbols `& % ( ) # ; ! ' ^ ,` | Info |
| Japanese or spaces in the project path itself | Info |
| Typos (`Objec3d` → `Object3d`, `Lihting` → `Lighting`) | Info |

Typos: the name without the extension and suffixes like `.VS` / `.PS` is compared with names in the project (class names, function names, other file names that appear 2 or more times)
and with a built-in list of English words (graphics and game terms like Lighting, Texture, Particle), reporting names of 6 or more characters that differ by exactly one letter.
Differences only in digits (Enemy1, Enemy2), only in case, plurals, and one being a prefix or suffix of the other (Direct and DirectX) are not reported.

### Junk

| Finds | Mark |
|---|---|
| Folders whose names contain `$(`, `(SolutionDir)`, `(ProjectName)`, `%…%`, etc. (left by a mistyped macro in an output path setting). "empty" if there is nothing inside | ! |
| Production-only files the game does not read (.blend, .psd, .clip, etc.) in folders of loaded files, with their size | Info |
| `Thumbs.db`, `desktop.ini` | Info |
| Dumps and logs not excluded from git (`*.dmp`, `*.log`) | Info |
| Assets that seem unused (below) | Info |
| Images that are too large: .png, .jpg, .dds, .bmp, .tga with a side over 4096 (with dimensions and the approximate MB on the GPU including mipmaps) | Info |
| Large WAV: .wav over 8 MB (with length, frequency, stereo or not, bit depth) | Info |

Assets that seem unused:

- Asset folders = folders directly under the project folder that contain files or folders the code reads directly (`resources`, `Resources`, etc.). Images, models, sounds, etc. under them are checked.
- An asset is considered "used" if its name (with or without extension, or the name of the folder it is in) appears in any of:
  strings in the code, files read by .obj / .mtl (followed from the used .obj files), shader `#include`s, the .vcxproj,
  text data in the asset folders (.json, custom formats, e.g. sound names written in effect presets),
  linked libraries (.lib files named in the .vcxproj's `AdditionalDependencies`, searched in the solution folder and above; assets the engine reads, like KamataEngine's `debugfont.png` and `axis`).
  If no name is in `AdditionalDependencies`, only path-shaped strings inside .lib / .dll files under the solution folder are used (excluding ones without asset names, like dxcompiler and the FBX SDK).
- If the code reads a whole folder below an asset folder (enumerating `"resources/fireworks/presets"`), everything inside is "used". The asset folder itself (`"Resources/"`) is often written as a name prefix, so it is not treated as read whole.
- Names built at run time (`"enemy" + std::to_string(i) + ".png"`) cannot be known, so they may be reported even when used. In that case, right-click → "Don't show this item".

### Code

| Finds | Mark |
|---|---|
| Mixing up degrees and radians: passing a variable named `deg` / `degree`, or a multiple of 5 between 7 and 720 (`90.0f`, `45`), to a function taking radians (`sinf`, `cosf`, `XMMatrixRotationY`, `XMMatrixPerspectiveFovLH`, etc., and your own functions whose parameter names start with `rad`, `radian` or `fov`) | ! |
| For ImGui `Begin` / `End` pairs (`BeginChild`, `TreeNode` / `TreePop`, `PushID` / `PopID`, `PushStyleVar` / `PopStyleVar`, etc.): exiting with `return` without calling `End`, not calling `End` when `Begin` returns false as in `if (Begin(…)) { … End(); }`, calling `TreePop` without checking the return value of `TreeNode` | × |
| More `Begin`s than `End`s in the same function (also `Map` / `Unmap`, PIX `BeginEvent` / `EndEvent`, `EnterCriticalSection` / `LeaveCriticalSection`, `lock` / `unlock`). Functions whose names contain Begin, Start or Push, and pairs with extra `End`s in another function, are not reported | ! |

| Breaks only in Release: calling a function or assigning inside `assert` (`assert(Initialize())`; in Release the whole `assert` disappears and it is never called). `Get`, `Is`, `size` and const member functions are excluded | × |
| Breaks only in Release: member or global variables assigned or `Initialize`d only inside `#ifdef _DEBUG` (also `USE_IMGUI`, `#ifndef NDEBUG`) and used outside it (uses checked with `if (p)` first are excluded) | × (pointers), ! (others) |

### Rendering

Finds, from the shape of the code, causes of DirectX 12 images that are **wrong even though there are no errors and no debug layer messages**.
When the index is built, calls to D3D12 functions and the assignments around them (`barrier.Transition.StateBefore = …`, `wvpData->WVP = …`, etc.) are recorded per function in order, and "Check" evaluates them.
The execution order across functions is unknown, so it decides by the order within one function and by whether something exists anywhere in the project.

| Finds | What happens | Mark |
|---|---|---|
| Calling `DrawInstanced` in a loop while rewriting the same mapped constant buffer (`wvpData->WVP = …`) | The GPU draws after ExecuteCommandLists, so every object is drawn with the last value written (on top of each other) | × (! if it calls your own Draw function) |
| Within one function, the `StateAfter` of a barrier differs from the `StateBefore` of the next | Reading before writing finishes, stale caches. Broken or flickering image | × |
| No barrier returns the screen image (a resource whose name contains swapChain or backBuffer) to `PRESENT` | The drawn image does not appear, or flickers | × |
| Transitioned to `RENDER_TARGET`, but no barrier anywhere transitions it back | The next frame's `StateBefore` no longer matches the current state | ! |
| An SRV is created for a drawn image (a resource transitioned to `RENDER_TARGET`), but no barrier transitions it to `PIXEL_SHADER_RESOURCE` | Reads an unfinished or black image | × |
| `ExecuteCommandLists` exists, but nothing waits for the GPU anywhere (`WaitForSingleObject`, `SetEventOnCompletion(…, nullptr)`, your own functions whose names contain Wait, Flush or Sync) | Destroys things the GPU is using. Flickering, occasional crashes | × |
| Within one function, the command allocator is `Reset` after `ExecuteCommandLists` without waiting | Commands are erased mid-draw, or the GPU hangs | × |
| The descriptor position is offset by a hard-coded number (`handle.ptr += 32;`) | The size differs by GPU, so other PCs show a different texture | × |
| `SetGraphicsRootDescriptorTable` exists but `SetDescriptorHeaps` is nowhere, or they are in the wrong order in the same function | Textures cannot be read | ×, ! |
| Views created in two places at the same index of the same heap (an index written as a constant, or `GetCPUDescriptorHandleForHeapStart()` itself), or overlapping the index passed to `ImGui_ImplDX12_Init` | The later one overwrites the earlier one, and a different image appears | ! |
| `DrawInstanced` etc. exist but `RSSetViewports` or `RSSetScissorRects` is nowhere | The drawing area is 0 and nothing is drawn | × |
| Depth is cleared to 0 and the only comparisons are `LESS` / `LESS_EQUAL` (or cleared to 1 with only `GREATER` / `GREATER_EQUAL`) | Every pixel is discarded and nothing is drawn | × |
| There is a PSO with `DepthEnable = TRUE`, but the 4th argument (DSV) of `OMSetRenderTargets` is always nullptr | Front and back cannot be sorted | × |
| The viewport's `Width` is written but `MaxDepth` is not (ones initialized with `{…}` are excluded) | Depth is squashed to 0 | ! |
| Where matrices are written to mapped memory, some are transposed (`Transpose(…)`) and some are not (inverse-transposes for normals are excluded) | Some objects have the wrong orientation or position | ! |
| The combination of matrix conventions does not match (below) | Translation has no effect, distortion, nothing visible | ! (guess) |

Matrix convention check: combines how the shader packs matrices (`-Zpr` in a C++ string, `#pragma pack_matrix(row_major)` or `row_major float4x4` in .hlsl; column-major if none),
whether the C++ side transposes matrices written to mapped memory, and the direction of `mul` in .hlsl (`mul(vector, matrix)` or `mul(matrix, vector)`).
The shader sees the C++ matrix as is when it is "row-major packed and not transposed" or "column-major and transposed"; then `mul(vector, matrix)` is correct, otherwise `mul(matrix, vector)`.
This assumes the C++ matrices use the "vector × matrix" convention (DirectXMath, the classroom Matrix4x4), so it is reported as a guess. .hlsl files are read from under the project folder (excluding external library folders).

### Memory

| Finds | What happens | Mark |
|---|---|---|
| The size for `memcpy`, `memset` or `memmove` is `sizeof(pointer)` (the same for arrays received as parameters, `float m[16]`) | Only 8 bytes are copied | × |
| The element count (`v.size()`, `count`) is passed as the size as is (elements of 2 or more bytes, without multiplying by `sizeof`) | Only 1/element size is copied | × |
| Types with `std::string`, `std::vector`, virtual functions, etc. are overwritten whole with `memset` / `memcpy` | Internal pointers break and it crashes later | ! |
| Writing to mapped memory at an index beyond the resource size (`vertexData[3]` when created with `sizeof(VertexData) * 3`) | Corrupts other memory, or is ignored | × |
| `memcpy`ing more bytes than the resource size into mapped memory | Same as above | × |
| The intermediate buffer of `UpdateSubresources` (a local ComPtr) is released at the end of the function without waiting for the GPU | The texture becomes black or garbage | × |
| The return value of a function returning an intermediate buffer (`UploadTexture`, etc.) is discarded | Same as above | × |

The resource size is known for variables assigned the result of a call with a numeric size, like `CreateBufferResource(device, sizeof(X) * 3)`,
and for variables created with `CreateCommittedResource(…, IID_PPV_ARGS(&resource))` after `desc.Width = …`. Sizes decided at run time (`vertices.size()`) are not checked.

### Network

Looks at places where the game communicates over HTTP or HTTPS (WinHTTP, WinINet, libcurl, cpr, cpp-httplib, URLDownloadToFile).

| Finds | Mark |
|---|---|
| Calls that do not return until the reply arrives (`WinHttpSendRequest`, `WinHttpReceiveResponse`, `WinHttpReadData`, `InternetReadFile`, `curl_easy_perform`, `URLDownloadToFile`, `cpr::Get`, etc.) made from a function the game loop always runs every frame | × |
| The same calls made from the game loop (conditionally). Input and drawing both stop | ! |
| The same calls made outside the game loop (at startup or shutdown). If the connection fails, startup stops until the timeout | Info |
| HTTPS certificate verification turned off (`SECURITY_FLAG_IGNORE_…` passed to `WinHttpSetOption`, `INTERNET_FLAG_IGNORE_CERT_…`, `CURLOPT_SSL_VERIFYPEER` set to 0, `cpr::VerifySsl{false}`, etc.) | × |
| `http://` URLs written in code (excluding localhost, 192.168. and 10.; only in projects that use networking functions) | ! |
| Opened with `WinHttpOpen`, `InternetOpen` or `curl_easy_init`, but the closing function (`WinHttpCloseHandle`, `InternetCloseHandle`, `curl_easy_cleanup`) is nowhere | × |
| Strings that look like API keys or passwords written directly in the source (shapes like `sk-…`, `AIza…`, `ghp_…`, `AKIA…`, or strings of 12+ characters stored in variables named apiKey, secret, token, password). Only the beginning is shown, and only the beginning is kept in the index | × |

The game loop is found the same way as in the "Per frame" tab. Functions called inside lambdas passed to `std::thread`, `std::async` or `CreateThread` (and functions only called from there) are not on the main thread, so they are not reported as "freezing".
For WinHTTP, `WinHttpOpen` with `WINHTTP_FLAG_ASYNC` does not wait, so it is not reported.

### D3D12

| Finds | Mark |
|---|---|
| `ID3D12Resource`s created with `CreateCommittedResource` etc. but never named with `SetName` (or `SetPrivateData`, or your own function with Name in its name) (grouped per file). Without names, debug layer messages and PIX do not tell you which resource it is | Info |

### Submission

Checks whether it builds and runs as is right after cloning (on another PC). Git items are checked only when the project is inside a git repository.

| Finds | Mark |
|---|---|
| Absolute paths like `C:\` in the .vcxproj (include and library directories, etc.; the .vcxproj line is shown too) | × |
| Files listed in the .vcxproj do not exist | × |
| Files listed in the .vcxproj are not git added, or are excluded by .gitignore | × |
| Files the code reads are not git added | × |
| The working directory is changed only in .vcxproj.user (a file not put in git), and some files can only be read from there | ! |
| The .sln, .vcxproj or .vcxproj.filters is not in git | × |
| Uncommitted changes, unpushed commits | Info |

### Submission zip

Choose where to save with "Submission zip…" (the default is `<solution name>_<date>.zip` on the desktop); the zip is created and opened in Explorer with it selected.

- Included: in a git repository, the files in git plus files not added but not excluded either (`git ls-files -co --exclude-standard`).
  If the top of the repository is above the .sln folder, the whole repository (it often contains the engine and external libraries). Without git, everything under the .sln folder.
- Not included: `.git`, `.vs`, build output (the current output and intermediate directories, and x64, Debug etc. folders with build markers), folders left by broken macros,
  `*.user`, `*.sdf`, `*.VC.db`, `*.ipch`, `*.pdb`, `*.ilk`, `*.dmp`, `*.log`, `Thumbs.db`, `desktop.ini`, etc.
- "Mitori" in the Output window shows the number of excluded items, and folders the .vcxproj reads that are outside the zip (`$(SolutionDir)..\External`, etc.). If they are outside, the zip alone cannot be built.
- Inside the zip, paths are `folder/…` (extracting creates one folder). Neither code nor project files are changed.

### Folders not checked

- `.git`, `.vs`, and external library folders (externals, External, imgui, DirectXTex, KamataEngine, etc.).
- Build output: the actual paths of the current configuration's "Output Directory" and "Intermediate Directory". Folder names alone (obj, x64) are not excluded (`resources/obj` may hold models).
  Output of earlier builds (x64\Debug from before a settings change, etc.) is excluded only when named x64, Debug, obj, etc. and containing build markers like .pdb or .tlog.
- File names and junk also skip files excluded by git (they are not part of the submission or the repository). The loaded-files check does look at excluded files.

### Limitations

- It checks the .cpp files in the index (those not excluded from the build) and the files under the folder with the .vcxproj.
- Loaded files are only those written as literal strings. Names built at run time (`"resources/" + name + ".png"`) cannot be known.
- Unused assets are searched by name, so names built at run time cannot be known (above).
- Code items (degrees vs. radians, Begin/End, Release-only breakage) only see the shapes recorded when the index was built. Calls inside macros and Begin/End split into different functions may be missed.
- Rendering, Memory and Network decide by the order within one function and by whether something exists anywhere in the project. Code split across functions (waiting in another function, transitioning a barrier back in another function)
  is still found by the "nowhere" checks (not returned to PRESENT, nothing waits, etc.), but order checks (Reset after Execute, etc.) work only within the same function.
  The engine's libraries (external folders such as KamataEngine) are not checked.

## Lists (Lists tab)

Lists how the game is built, across the whole project. Press "Build list" (the index must be built; it is fast because it does not reanalyze with clang).
Choose a kind in the box at the top; typing text shows only rows containing it. "Rows with notes only" shows only rows with marks such as duplicates. Double-click to go to the line.

| Kind | Lists | Notes and marks |
|---|---|---|
| Key input | `PushKey(DIK_…)`, `TriggerKey`, `ReleaseKey`, `GetAsyncKeyState`, XInput `wButtons & XINPUT_GAMEPAD_…`, and your own input enums (enums named Action, Button, Key, etc. passed to input functions, like `IsTriggered(Action::Jump)`), per scene or class. How pressed (just pressed, held, just released) | The same key checked in different functions of the same scene (class) (! if "just pressed": one press triggers both), or checked both as just pressed and as held |
| Collision pairs | Calls to your own functions whose names contain Collision, Collide, Intersect, Overlap or Hit, per pair of colliding objects (player and boss from `playerPosition` and `boss_->GetPos()`; local variables are traced back to their initializers) | How many places check the same pair |
| ImGui widgets | `ImGui::Begin` window names and the widgets inside (`DragFloat`, `SliderFloat`, `Checkbox`, `ColorEdit`, etc.): label, variable changed, code location. Outside `Begin` (in a separate function that draws widgets), the function name | The same label twice in the same window (!; ImGui uses labels as IDs, so only one works. Use `"name##1"` or `PushID`) |
| Tuning values | `const` / `constexpr` numbers (inside functions, only names starting with k, like `kSpeed`) and member variables with numeric initial values (`float speed_ = 0.3f;`; ones only filled with 0 are excluded), per class | Which ImGui widget can change it |
| Scene changes | `new XScene`, `std::make_unique<XScene>`, `ChangeScene(…)` (`SetNextScene`, etc.): from which scene and under what condition (the surrounding `if`). Outside scene classes (a `switch` in `main`, etc.), the source is the type of the scene variable in the surrounding `if` condition (`titleScene->IsFinished()` → TitleScene) or the `case` label | — |

- "Show as diagram" draws the scene changes in the "States" tab (scenes = rounded boxes, arrow labels = conditions).
  If scenes switch by changing an enum value (`Scene::kTitle`, etc.), choose that enum in the state diagram of the "States" tab.
- Identical lines in headers are merged. Up to 3,000 rows per file go into the table.

## COM lifetime (COM tab)

The lifetime of COM objects (`ID3D12Device`, etc.) is decided by reference counting. Creating one (`Create…`, `IID_PPV_ARGS(&p)`) hands you +1, `Release` is -1, and it is destroyed at 0.

How to use:

1. "Check ownership" (the index must be built). The upper list shows member variables holding COM objects (× Fix / ! Watch / ○, in that order). Double-click a row to go to the declaration.
2. Selecting a row lists where it is created, Released, borrowed, Detached and passed with & in the middle list. Double-click to go to that line.
3. When stopped while debugging, press "Current reference counts". The "Reference count" column shows the counts (also nullptr and unreadable).
4. When debugging ends, the lower list shows leaks (when the game calls `ReportLiveObjects`). Double-click a row to go to where that name was set.

To get a leak report, enable the D3D12 debug layer and call this at the very end of shutdown (after releasing the device and so on):

```cpp
#include <dxgidebug.h>
#pragma comment(lib, "dxguid.lib")

Microsoft::WRL::ComPtr<IDXGIDebug1> debug;
if (SUCCEEDED(DXGIGetDebugInterface1(0, IID_PPV_ARGS(&debug)))) {
    debug->ReportLiveObjects(DXGI_DEBUG_ALL, DXGI_DEBUG_RLO_ALL);
}
```

Naming objects when you create them, like `resource->SetName(L"PlayerVertexBuffer");`, puts that name in the report so you can tell which ones remained.

How it works:

- Ownership ("Check ownership"): collects member variables of classes that hold COM objects from the index, and judges them from where they are created, `Release`d and received from `Get()`.
  - ComPtr: owns it (Released automatically). If `&` is applied to a ComPtr and passed to something that is not a creating function (`SetDescriptorHeaps(1, &heap_)`, etc.), × Fix
    (`&` Releases the current contents before handing out the address, so the contents are lost; to just pass it, use `GetAddressOf()`). `Detach` is a warning.
  - Created and received into a raw pointer with no Release → × Fix (leak). If it is Released, a warning (with ComPtr, forgotten or double Releases cannot happen).
  - A raw pointer received from `Get()`, or with neither creation nor Release → borrowed (do not use it longer than its owner).
  - Selecting a row lists where it is created, Released and borrowed below (double-click to go to the code). Raw pointers are treated as COM by names like `ID3D…`, `IDXGI…`, `IDxc…`.
- Current reference counts: while stopped in the debugger, reads the reference counts of the members (and static members) of the stopped function's class.
  Calls `AddRef()` and `Release()` once each and shows the number `Release()` returned (the count goes back to what it was). Only when you press the button.
- Leaks: when debugging ends, lists the D3D12 / D3D11 / DXGI `Live …` reports from the Output window (Debug) (printed when `ReportLiveObjects` is called).
  If a name was set (`SetName(L"…")`), the place that writes the name is searched in the source (double-click to go there). The device itself and objects with Refcount 0 (only used internally by other objects) are shown separately.

## Changes at each stop (Changes tab)

Each time execution stops in a member function, reads and remembers the members of `*this`, and lists what changed since the same object last stopped.
VS Watch and Locals only turn values red that changed in "the previous step", and the inside of collapsed members is not visible.
Here you can see, across all members, "what changed in this enemy since it last stopped in `Enemy::Update`".

How to use:

1. Turn on "Compare the members of this at every stop" (off by default).
2. Put a breakpoint inside a member function and debug. Comparison starts from the 2nd stop on the same object.
   Turning it on while already stopped reads immediately. "Read now" rereads the current `*this` at the stop (after changing values in Watch, etc.).
3. List: change (● = value changed / added / removed (elements of a vector added or removed, etc.)), member, value compared against, current value, type. Changed rows are orange and bold.
   "Show:" switches between changed only (default) and all.
4. "Compare with:": the previous stop (same object, default), or another object of the same class (another instance from an earlier stop).
   Comparing with another object shows which members differ between "the broken enemy" and "a normal enemy".

Rules:

- Objects are identified by "class + address of this". Up to 64 are remembered. They are forgotten at the next stop after debugging ends (the same address may be a different object).
- Reads up to 400 values, 4 levels, and 32 elements per array or vector (when more, the top line says "truncated"). Pointers are not followed; the pointer values (what they point to) are compared.
  Base class members are listed as members of the class itself.
- Values are read one by one the same way as the Watch window, so each stop may take tens to hundreds of ms (the time taken is shown on the top line). Turn it off if stepping feels slow.
- Nothing is read when stopped outside member functions (`main`, static functions).

## Matrices and vectors at the stop (Matrix tab)

<!-- IMAGE: docs/images/matrix.en.png (shot list in docs/images/README.md). Remove the comment markers once the file exists.
![Matrix decoded into translation, rotation and scale](docs/images/matrix.en.png)
-->

Finds matrices and vectors in local variables, members of `*this` and expressions you specify at the stop, and breaks 4x4 matrices into "translation, rotation (angles), scale".
VS Watch shows only 16 numbers, so "what this matrix does" or "whether it is transposed" needs your own calculation.
Here, suspicious values (NaN, all zero, transposition mix-ups, missing normalization, degrees vs. radians, etc.) are marked.

How to use:

1. Turn on "Read at every stop" (off by default). Turning it on while already stopped reads immediately. "Read now" rereads the current values at the stop.
2. Stop at a breakpoint (for example, after building the matrices in `Object3d::Update`).
3. List: state (○ / ! warning / × problem), name, kind, reading. Problems come first. "Problems only" filters them.
4. Selecting a row shows the 4x4 numbers below (memory order; the 1st row is `m[0][0] m[0][1] m[0][2] m[0][3]`) with the reading and the explanation of marks.
5. For things not found automatically (arrays behind pointers, matrices of other objects), enter an "Expression:" and press "Add" (or Enter).
   Same expressions as the Watch window (e.g. `transformData_->WVP`, `camera->viewMatrix_`, `*bones`). Regardless of type name, 16 or 9 numbers are read as a matrix and 2 to 4 numbers as a vector.
   Added expressions are reread at every stop (they remain after debugging ends; "Clear expressions" removes them all).

Found automatically:

- Local variables and members of `*this` whose type name contains `Matrix`, `Vector2/3/4`, `Vec`, `XMFLOAT`, `XMMATRIX`, `XMVECTOR`, `Quaternion`, `float4x4`, `Color`, etc., and arrays like `float[16]`.
- Structs that group matrices (`TransformationMatrix { WVP, World }`, etc.) list each matrix inside (`transformData_.WVP`).
  Other structs (`Transform { scale, rotate, translate }`) are searched 2 levels deep.
- Pointers to matrices or `Transform` types (mapped `transformData_`, etc.) are followed once if not null.
- The insides of `std::`, `ComPtr` and smart pointers are not searched.

Reading 4x4 matrices:

| Shape | How it is recognized | Shown |
|---|---|---|
| Identity | 1 on the diagonal, 0 elsewhere | "Identity matrix (no transformation)" |
| Row-vector form (the DirectX / HLSL `mul(v, M)` convention) | 4th column is (0, 0, 0, 1), translation in the 4th row | Translation, rotation (X, Y, Z in degrees), scale |
| Column-vector form (transposed) | 4th row is (0, 0, 0, 1), translation in the 4th column | The same (transposed before splitting). Notes that passing it as is to `mul(v, M)` loses the translation and distorts |
| Perspective projection | `m[2][3]` is ±1, `m[3][3]` is 0, etc. | Left- or right-handed, vertical field of view (degrees), aspect ratio, near, far |
| Multiplied with a projection (WVP, etc.) | None of the above | Not split ("includes projection") |

- Rotation angles are computed assuming rotation in X → Y → Z order (Rx·Ry·Rz in row-vector form, the same order as the classroom `MakeAffineMatrix` `Multiply(rotateX, Multiply(rotateY, rotateZ))`).
  For matrices built in a different order the angle values will not match (scale, translation and marks are still correct). When Y is near ±90° (gimbal lock), Z is taken as 0 and X is computed.
- 3x3 matrices (9 numbers) are also split into rotation and scale.

Marks (× problem, ! warning):

| Mark | Applies to | Meaning |
|---|---|---|
| × | All | Contains NaN or infinity (which element). Everything multiplied by it becomes NaN and nothing is drawn |
| × | Matrices | All zero (never written). An axis with scale 0 (no inverse; the normal matrix becomes NaN) |
| ! | Matrices | Axes are not perpendicular (shear: multiplied in an order other than S·R·T, or a rotated child under a non-uniformly scaled parent) |
| ! | Matrices | Mirrored (negative scale; faces disappear with culling) |
| ! | Matrices | Form (row / column vector) differs from other matrices read at the same time (a missing or extra Transpose). Names containing `normal`, `inverse`, `inv` or `transpose` are considered intentionally transposed and not compared |
| ! | Matrices | Translation over 100,000 (unit mix-up, or adding every frame) |
| × / ! | Perspective projection | near is 0 or less, far is not greater than near (swapped), far / near over 1,000,000 (insufficient depth precision), field of view under 1° or over 170° (degrees vs. radians) |
| × / ! | 3D vectors named direction, dir, normal, axis, forward, up | Length 0 (NaN when normalized), length not 1 (missing Normalize) |
| ! | 3D vectors named rotate, rot, rotation, euler | Has integer values of 7 or more (possibly degrees put in as is). The reading also shows the values in degrees |
| × / ! | 4D vectors whose type or name is Quaternion, quat, orientation | Length 0, length not 1. Shows the rotation angle and axis (assumes (x, y, z, w) order) |
| ! | 4D vectors named color | a is 0 (transparent; not drawn with discard) |
| × | Vectors named scale | Has a 0 |

Rules:

- It reads only at stops (when on) or when "Read now" is pressed. Nothing happens while the game runs.
- Values are read one by one the same way as the Watch window. It stops at 60 items or 3,000 exchanges with the debugger (the top line says "truncated" and shows the time taken).
  If stepping feels slow, turn it off and use "Read now".
- Small errors (1/10,000 of the matrix's magnitude) are treated as 0.

### NaN source

Select a matrix or vector with NaN or infinity (or another × problem) and press "NaN source"; the list on the right shows where that variable gets its values and calculations that can produce NaN.

- Variable searched for: the selected name (for `this->worldMatrix_`, `wvp`, `transform_.translation`: `transform_` and `translation`).
  If it is declared inside the stopped function (or as a parameter), it is treated as a local variable and searched within that function. Otherwise it is treated as a member variable and searched in the functions of that class
  (if not in the class, `obj.x = …` / `obj->x = …` across the whole project).
- Where values are set: assignments (`=`, `+=`, etc.), initialization, receiving through `&x` passed to a function, `x.Normalize()`, etc.
- Calculation of values used: lines computing local variables on the right side of a setting line (`inverseLength` in `facing_.x = direction.x * inverseLength;`) (one level only).
- Inside called functions: lines that can produce NaN inside project functions called from a setting line (`Normalize`, `MakeAffineMatrix`, etc.) (one level only).
- Reasons NaN can occur (rows with !): division by something other than a nonzero number (0 ÷ 0), `sqrt` (negative numbers), `acos` / `asin` (outside -1 to 1), `log`, `pow`, `fmod`,
  normalization (length 0), inverse matrices (determinant 0), `tan` (90°), projection matrices (aspect ratio, near and far).
- If nothing is found, it suggests the possibility of "used without initialization". Double-click to go to the line.
- Uses the function ranges in the index and the file text (no reanalysis with clang). Only when the button is pressed. The game stays stopped.

## Object diagram at the stop (Object diagram tab)

From `this` and local variables at the debugger stop, follows pointers and draws the actual objects as boxes and pointers as arrows.
A class diagram shows "relationships between types"; this shows "relationships between objects in memory now".
You can see which enemy points to which player, whether two places own the same object, and whether something points to freed memory.

How to use:

1. Start debugging and stop at a breakpoint.
2. Open the "Object diagram" tab and press "Draw with current values". With "Redraw at each stop" on (default), it redraws at every stop while this tab is open
   (nothing is read while you look at other tabs, so stepping is not slowed down).
3. To change the starting point, enter an expression in "Start:" and press Enter (e.g. `player_`, `gameScene_->enemies_[0]`, `*this`). If empty, it starts from `this` and local variables.
4. "Depth:" sets how many levels of pointers to follow (default 3; boxes beyond show only type and address), "Limit:" sets the number of boxes (default 40).
5. The lower list shows suspicious values. Selecting a row moves to that box in the diagram.

Reading the diagram:

| Element | Meaning |
|---|---|
| Box | One object. The header is the type name, with the address below (the `this` box has a "center" mark and a thick border, and the address reads "this · 0x…"). The same address is one box |
| Rows in a box | Members held by value (`hp_ = 100`, `position_ = {x=1.0 …}`), nullptr pointers, and pointers not followed (`char*`, COM interfaces, `std::` types). Up to 14 rows (rows with ⚠ are always shown) |
| "Local variables of <function>" box | Local variables of the stopped function. Local variables of user types held by value (`Player player;`) become separate boxes connected by black-diamond lines |
| Black-diamond line | `std::unique_ptr` (destroyed with its owner; the diamond side is the owner) |
| White-diamond line | `std::shared_ptr`, `ComPtr` (shared ownership; a `ComPtr` pointing to a COM interface is not followed and becomes a row) |
| Arrow | Raw pointer (just points) |
| Dashed line | `std::weak_ptr` |
| Line label | Member variable name. `std::vector` elements are like `enemies_[0]` (lines for the first 8, with a row "size=n (lines for the first 8 only)") |
| Thick orange border | Box with suspicious values |

Base class members are listed together inside the derived class's box.

Suspicious values (× problem, ! warning, • info):

| Mark | Meaning |
|---|---|
| × | A pointer holds a fill value of the debug CRT (`0xDDDDDDDD` = after delete, `0xFEEEFEEE` = after HeapFree, `0xCDCDCDCD` = new'd but not initialized, `0xCCCCCCCC` = uninitialized local variable, `0xBAADF00D`, `0xABABABAB`, `0xFDFDFDFD`). Using it crashes or reads corrupted values |
| × | The virtual function table pointer (`__vfptr`) holds one of the values above (a freed object is in use) |
| × | A pointer near nullptr, like 0x8 (the address of a member of a nullptr object was stored) |
| × | The memory it points to cannot be read (freed or a broken pointer) |
| × | Two `unique_ptr`s own the same object (when one deletes it, the other points to freed memory, and it is deleted twice at the end) |
| ! | `int` / `float` members hold uninitialized memory values (`-842150451` = 0xCDCDCDCD, `-858993460` = 0xCCCCCCCC, `-4.31602e+08`, etc.) |
| ! | `shared_ptr`s form a cycle (they own each other, so neither is freed; make one a `weak_ptr`) |
| • | Objects pointed to from 3 or more places |

Rules:

- It reads only when "Draw with current values" is pressed and at stops while this tab is open. Nothing happens while the game runs.
- Values are read one by one the same way as the Watch window. It stops at 4,000 exchanges with the debugger or at the box limit (the top line shows the time taken and the number of exchanges).
- Fill values (`0xDDDDDDDD`, etc.) are written only in Debug builds (the debug CRT). In Release, freed memory looks like normal values.
- The insides of `std::unique_ptr`, `std::shared_ptr` and `std::vector` are read using the layout of the MSVC standard library (`_Mypair._Myval2`, `_Ptr`). The contents of `std::list`, `std::map` and `std::array` are not followed (the row shows only the count).
- When execution resumes, the diagram keeps the values of the last stop (the top line says "Running (the diagram shows the values from the previous stop).").

## Memory leaks (Memory leaks tab)

Turns the CRT memory leak list printed to the Output window (Debug) when debugging ends (from `Detected memory leaks!` to `Object dump complete.`) into a table.
Unlike "Missing delete" in the Issues tab (which looks at the shape of the code), this shows **memory actually left over after running**.

To get the list, enable leak detection in the project (works only in Debug builds):

```cpp
#include <crtdbg.h>

int WINAPI WinMain(...) {
    _CrtSetDbgFlag(_CRTDBG_ALLOC_MEM_DF | _CRTDBG_LEAK_CHECK_DF); // print the list on exit
    ...
}
```

How to use:

1. Run with debugging and quit the game. After a moment, the list appears ("Read from output" also reads it; the last list is used).
2. Table: number (which allocation), size, count, allocated at, likely contents, first bytes.
   With "Group same size and location" on, leaks with the same cause (new in a loop, etc.) become one row, sorted by count.
3. If the allocation site is shown (with `_CRTDBG_MAP_ALLOC`, or for malloc), double-click to open it.
4. If not, select one and press "Break on this number and start debugging". It starts the next debugging session with a temporary breakpoint at the entry point (`main`, `WinMain`, `wWinMain`, `wmain`),
   writes that number to `_crtBreakAlloc` at the entry, and continues automatically. Execution stops with "A breakpoint has been triggered" at the moment that allocation happens,
   so go up the call stack (Ctrl+Alt+C) to find your code that called new or malloc. The temporary breakpoint is removed at the entry. "Cancel break" cancels the reservation.

Likely contents: `CD CD …` = allocated but never written, all zero, looks like a string (`"player.png"`), a row of floats (coordinates, colors, matrices), starts with a pointer (classes with virtual functions, etc.).

Limitations:

- Breaking on a number works only when allocations happen in the same order every time (if input, time or random numbers change the number of allocations, the numbers shift).
- Allocations before the entry point (global and static initialization; small numbers) may not be catchable by stopping at the entry.
- `_crtBreakAlloc` exists only in the debug CRT (Debug builds). If it cannot be written, it says so.
- `_CRTDBG_MAP_ALLOC` often does not work for `new`, so breaking on the number is the more reliable way to find the allocation site.

## Value history (History tab)

Shows "where and how" values changed as a timeline table. There are two ways to record, and both are mixed in the same table.

| | Recording at every stop (watch list) | Recording at write sites (tracepoints) |
|---|---|---|
| How to start | Add expressions in the "History" tab | Track a variable in the "Track" tab → "Record values at write sites" |
| When recorded | At every breakpoint or step stop (a row is added only when the value changed) | Every time a line that changes it runs (without stopping) |
| Before / After | Value at the previous stop / value now | Value before the line runs / value when the same variable (same address) is next recorded |
| Cost while running | None (evaluated only at stops) | Pauses briefly each time to read the value; kept down by the limits below |

How to use (recording at every stop):

1. Write an expression in "Watch expressions:" (the same syntax as the Watch window: `player.hp`, `enemies[0].pos.x`) and press Enter (or "Add").
   If a variable is tracked in the "Track" tab, "Add tracked symbol" adds it. Expressions are listed below; select one and press "Delete" to remove it.
2. While debugging, they are evaluated at every breakpoint and step stop, and a row is added when the value changed.

How to use (recording at write sites):

1. Track a variable in the "Track" tab and press "Record values at write sites". The status appears on the "Recording at write sites: …" line.
2. While debugging, a row is added every time a line that changes it runs. "Stop recording" removes the tracepoints.

Table:

- Columns: `#` (order recorded), trigger (breakpoint / step / exception / pause / write site / notice), expression, before, after, function, file, line.
- Rows whose value changed are bold. "Notice" rows (recording stopped, limits reached, etc.) are italic. "Broken / Holds" rows from condition checks also go here.
- "Show:": changed rows only (default) / all. "Clear" empties the table. Double-click a row to go to that place.

Chart (open "Chart" below the table):

- Draws the numeric values recorded as a line per expression, in recording order (evenly spaced horizontally). Choose with "Expression:" (default: the expression with the most points).
  `int`, `float`, `bool` (true = 1), and structs like `{x=1.0 y=2.0 z=0.0}` per component (`pos.x`, `pos.y`, …). Pointers and strings are not shown.
- Uses the "after" values (for recording at stops, the value at that stop; for write sites, the value after that line ran).
- Hover over a point to see the value, number, trigger and function. Click to select that row in the table (double-click goes to the code).
- The vertical scale shows the maximum and minimum (and 0 if it is in range). The horizontal ends are the first and last `#`. The top line shows the number of points, minimum, maximum and the last value.
- Nothing is built while the chart is closed.

### Timing chart

Choosing "Timing chart (all expressions)" in the box to the left of the chart stacks all recorded expressions vertically on the same horizontal axis (the record number `#`).
It is for viewing the change points of several values side by side, like "HP dropped right after the player's state changed to Jump".

- One lane = one expression (structs get one lane per component; up to 24 lanes). A value is assumed to stay the same until the next record (the watch list records only changes).
- `bool` = a high (true) / low (false) line. Numbers = a step line within the lane (minimum to maximum on the left). Others (enums, strings, etc.) = bands labeled with the value (changes drawn as `×`).
- The horizontal axis is the record number, not time (time spent stopped has nothing to do with game time).
- Hover over a lane to see the value at that point and how long it lasted. Click to select that row in the table.

Rules to keep the game from slowing down:

- Neither does anything until you start it. If the watch list is empty, nothing happens at stops.
- Tracepoints are placed only on lines that change the variable (not on lines that read it).
- Recording is stopped automatically for lines hit more than 10 times per second (code that runs every frame, etc.). For such lines, use a normal breakpoint + the watch list.
- Expressions containing function calls, `++` or assignments are not recorded (they would run at every evaluation and change behavior).
- Up to 5,000 rows. Up to 10 watched expressions.
- The Output window (Debug) is read every 0.25 seconds, only for what was added. The table is redrawn once per batch.

Notes:

- Tracepoint messages (`[[Mitori:1]]|~|…`) also appear in "Debug" in the Output window. Mitori reads them to build the table.
- Tracepoints also appear in the VS Breakpoints window. They are removed when recording stops and when VS exits. Ones left behind by a VS crash are removed at the next startup.
- The range of write sites is the same as Track (this file and the headers it #includes). Changes in other files show up within the "after" values.

## Bugs and requests

Send them as [GitHub issues](https://github.com/MS072300/Mitori/issues/new/choose) (a GitHub account is required). Japanese or English is fine.

- Opening them from "Report a bug" or "Request a feature" at the bottom of the Guide tab fills in the Mitori and Visual Studio versions and the language.
- For bugs, steps to reproduce, as much code as you can share (a minimal C++ / HLSL sample) and the lines in "Mitori" in the Output window make fixing much easier.
- Features that Visual Studio or ReSharper C++ already have are generally out of scope.

## Development

Building, tests, internals, the analyzer CLI, adding a language and the release procedure are in [docs/development.md](docs/development.md).
Changes are recorded in [CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE). Licenses for libclang and clang's built-in headers (Apache-2.0 WITH LLVM-exception) and other components bundled in the VSIX are in [third_party/THIRD-PARTY-NOTICES.txt](third_party/THIRD-PARTY-NOTICES.txt).

