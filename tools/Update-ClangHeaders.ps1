<#
.SYNOPSIS
    clang の組み込みヘッダ（resource-dir）を third_party/clang に写す。

.DESCRIPTION
    NuGet の libclang には libclang.dll しか入っておらず、stddef.h・intrin.h などの
    clang 組み込みヘッダが無い。MSVC のヘッダはこれらを include するので、無いと解析が壊れる。
    そこで、インストール済みの LLVM から同じメジャーバージョンのヘッダを写して、リポジトリに入れておく。
    ビルドすると VSIX の Analyzer\clang\<メジャー>\include に入る。

    ClangSharp（libclang）のメジャーバージョンを上げたときに、新しいメジャーの LLVM を入れてから実行する。
    x86/x64 の Windows で使わないヘッダ（ARM・RISC-V・CUDA・OpenCL など）は省く。

.PARAMETER LlvmRoot
    LLVM をインストールしたフォルダ。既定は C:\Program Files\LLVM。

.PARAMETER Major
    写すメジャーバージョン。既定は LlvmRoot\lib\clang の下にある最大の番号。

.EXAMPLE
    winget install LLVM.LLVM
    .\tools\Update-ClangHeaders.ps1
#>
[CmdletBinding()]
param(
    [string]$LlvmRoot = (Join-Path $env:ProgramFiles 'LLVM'),
    [int]$Major = 0
)

$ErrorActionPreference = 'Stop'

$clangLib = Join-Path $LlvmRoot 'lib\clang'
if (-not (Test-Path $clangLib)) {
    throw "LLVM が見つかりません: $clangLib （winget install LLVM.LLVM で入れる）"
}

if ($Major -eq 0) {
    $Major = Get-ChildItem $clangLib -Directory |
        Where-Object { $_.Name -match '^\d+$' } |
        ForEach-Object { [int]$_.Name } |
        Sort-Object -Descending |
        Select-Object -First 1
}

$source = Join-Path $clangLib "$Major\include"
if (-not (Test-Path (Join-Path $source 'stddef.h'))) {
    throw "組み込みヘッダが見つかりません: $source"
}

$repoRoot = Split-Path $PSScriptRoot -Parent
$destination = Join-Path $repoRoot "third_party\clang\$Major\include"

# x86/x64 の Windows では include されないヘッダ。入れると VSIX が 7 MB ほど大きくなる。
$skip = @(
    'arm_*', 'arm64*', 'riscv_*', 'sifive_*', 'andes_*', 'hexagon*', 'hvx_*',
    '__clang_cuda*', '__clang_hip*', '__clang_spirv*', 'cuda_wrappers', 'opencl-c*',
    'altivec.h', 'vecintrin.h', 'htmintrin.h', 'htmxlintrin.h', 's390intrin.h',
    'velintrin*', 'wasm_*', 'lasxintrin.h', 'lsxintrin.h', 'larchintrin.h',
    'nvptxintrin.h', 'amdgpuintrin.h', 'gpuintrin.h',
    'ppc_wrappers', 'openmp_wrappers', 'llvm_libc_wrappers', 'llvm_offload_wrappers', 'zos_wrappers',
    'fuzzer', 'orc', 'profile', 'sanitizer', 'xray'
)

if (Test-Path $destination) {
    Remove-Item $destination -Recurse -Force
}
New-Item -ItemType Directory -Force $destination | Out-Null

$copied = 0
Get-ChildItem $source | ForEach-Object {
    $name = $_.Name
    if ($skip | Where-Object { $name -like $_ }) {
        return
    }
    Copy-Item $_.FullName (Join-Path $destination $name) -Recurse
    $copied++
}

# 古いメジャーのフォルダを消す（同梱するのは 1 つだけ）。
Get-ChildItem (Join-Path $repoRoot 'third_party\clang') -Directory |
    Where-Object { $_.Name -match '^\d+$' -and [int]$_.Name -ne $Major } |
    Remove-Item -Recurse -Force

$size = (Get-ChildItem $destination -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
$version = & (Join-Path $LlvmRoot 'bin\clang.exe') --version | Select-Object -First 1
Set-Content -Encoding utf8 (Join-Path $repoRoot "third_party\clang\$Major\VERSION.txt") $version

Write-Host ("{0} 個を写した（{1:N1} MB）: {2}" -f $copied, $size, $destination)
Write-Host "元: $version"
