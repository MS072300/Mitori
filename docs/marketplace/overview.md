# Mitori

A Visual Studio extension for C++, especially DirectX 12 games. It turns code into diagrams and lists, makes values easier to see when the debugger stops, and finds issues before you submit your project. **It never rewrites your code**, and all analysis runs locally; your code is never sent anywhere.

- Visual Studio 2022 (17.x) / 2026 (18.x), x64, Community, Professional and Enterprise
- English and Japanese UI (Tools > Options > Mitori > General)
- No LLVM installation needed (clang's headers are bundled). The analysis server needs the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0)

Open it from **View > Other Windows > Mitori**. The first tab, "Guide", lists what to press for each task.

## Read code

- **Track** every read and write of a variable or call of a function, across the project.
- **Class diagram**, **call graph**, **structure chart**, **sequence and communication diagrams**, **flowchart** (with complexity) and **N-S chart** for a function.
- **#include graph**, **folder dependencies**, **state diagram** of an enum-driven state machine.
- **Virtual functions and memory layout**: overrides, padding and `sizeof`.
- **Lists** of key input, collision pairs, ImGui widgets, tuning values and scene changes.
- **Change diagram**: the functions you changed and what they affect, before committing.
- Export diagrams as PNG images or Mermaid text.

## While debugging

- **Current values** next to the code and in the class diagram, without typing into Watch.
- **Execution position on the flowchart**, with the path taken.
- **Condition checks** evaluated at every stop (`hp_ >= 0`), with the range where they broke.
- **Changes at each stop**: what changed in `*this` since the same object last stopped.
- **Value history** with a chart and a timing chart, recorded at stops or at write sites (tracepoints).
- **Matrices and vectors** decoded into translation, rotation and scale, with marks for NaN, transposition mix-ups and degrees vs. radians, plus where a NaN came from.
- **Object diagram** of the objects in memory now, with freed or uninitialized pointers marked.
- **Memory leaks** from the CRT report as a table, with "break on this allocation number".

## DirectX 12

- **Shader buffers vs. C++ structs**: finds 16-byte packing mismatches between `cbuffer` / `StructuredBuffer` and your structs, and shows the values the GPU actually reads.
- **Buffer contents**: vertices and indices as a table and a wireframe, with NaNs, zero rows and bad normals marked.
- **Pipeline vs. shaders**: root signature, input layout, VS → PS, render target formats and root parameter indices cross-checked per `CreateGraphicsPipelineState`.
- **Debug layer messages** explained and linked to candidate lines.
- **COM lifetime**: ComPtr misuse, missing `Release`, current reference counts and leak reports.
- **Heavy per-frame work**: resource creation, shader compilation, file reads and `new` reached every frame from the main loop.

## Project checks

Finds things that work but cause trouble: missing `delete`, missing or git-ignored asset files, absolute paths, Release-only bugs, ImGui `Begin`/`End` mismatches, barrier and fence mistakes that give a wrong image without any error, `memcpy` size bugs, blocking network calls and API keys in code, and whether the project builds right after cloning on another PC. It can also create a clean zip for submission.

Full documentation: see the README in the GitHub repository.
