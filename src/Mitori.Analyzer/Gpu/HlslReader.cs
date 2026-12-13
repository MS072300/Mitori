using System.Text;
using System.Text.RegularExpressions;

namespace Mitori.Analyzer.Gpu;

/// <summary>HLSL の構造体（struct）。</summary>
internal sealed class HlslStruct
{
    public required string Name { get; init; }
    public required string FilePath { get; init; }
    public int Line { get; init; }
    public List<HlslMember> Members { get; } = new();

    /// <summary>宣言した場所での #pragma pack_matrix(row_major)。</summary>
    public bool RowMajorDefault { get; init; }
}

/// <summary>struct・cbuffer のメンバ 1 つ。</summary>
internal sealed class HlslMember
{
    public required string TypeName { get; init; }
    public required string Name { get; init; }
    public int Line { get; init; }

    /// <summary>配列の大きさを決める式（"[N]" の中身）。多次元なら複数。</summary>
    public List<List<string>> ArrayDimensions { get; } = new();

    /// <summary>row_major / column_major を書いていれば true / false。</summary>
    public bool? RowMajor { get; init; }

    /// <summary>packoffset(c4.w) のバイト位置。</summary>
    public long? PackOffset { get; set; }

    /// <summary>": POSITION0" のセマンティクス（頂点シェーダーの入出力の構造体）。</summary>
    public string? Semantic { get; set; }
}

/// <summary>
/// シェーダーが使うレジスタ 1 つ（cbuffer・ConstantBuffer&lt;T&gt;・Texture2D・StructuredBuffer・RWTexture2D・SamplerState など）。
/// </summary>
internal sealed class HlslBinding
{
    /// <summary>宣言の型（"ConstantBuffer&lt;MaterialData&gt;"、"cbuffer"、"Texture2D&lt;float4&gt;"、"SamplerState"）。</summary>
    public required string Kind { get; init; }
    public required string Name { get; init; }

    /// <summary>'b' = 定数バッファ、't' = SRV、'u' = UAV、's' = サンプラー。</summary>
    public char Class { get; init; }

    /// <summary>register(b2) の 2。書いていなければ null（コンパイラが決める）。</summary>
    public long? Index { get; init; }
    public long Space { get; init; }

    /// <summary>配列の要素数。[] なら null（上限なし）。</summary>
    public long? Count { get; init; } = 1;

    /// <summary>cbuffer に直接書いたメンバの名前（使っているかを、メンバの名前で見るため）。</summary>
    public List<string> MemberNames { get; init; } = new();

    /// <summary>テクスチャ（Texture〜・RWTexture〜）。ルートの SRV・UAV（バッファ専用）には置けない。</summary>
    public bool IsTexture => Kind.Contains("Texture", StringComparison.Ordinal);

    public required string FilePath { get; init; }
    public int Line { get; init; }

    public string RegisterText => Index is { } index ? $"{Class}{index}{(Space != 0 ? $", space{Space}" : "")}" : $"{Class}?";
}

/// <summary>関数の引数 1 つ（入口の関数の入力・出力を見るため）。</summary>
internal sealed class HlslParameter
{
    public required string TypeName { get; init; }
    public required string Name { get; init; }
    public string? Semantic { get; init; }
    public bool IsOut { get; init; }
    public bool IsIn { get; init; } = true;
}

/// <summary>関数 1 つ。中身は、出てくる名前（呼んでいる関数・使っている変数）だけ控える。</summary>
internal sealed class HlslFunction
{
    public required string Name { get; init; }
    public required string ReturnType { get; init; }
    public string? ReturnSemantic { get; init; }
    public List<HlslParameter> Parameters { get; } = new();
    public HashSet<string> Identifiers { get; } = new(StringComparer.Ordinal);
    public required string FilePath { get; init; }
    public int Line { get; init; }
}

/// <summary>cbuffer・ConstantBuffer&lt;T&gt;・StructuredBuffer&lt;T&gt; の宣言 1 つ。</summary>
internal sealed class HlslBuffer
{
    /// <summary>"cbuffer" / "ConstantBuffer" / "StructuredBuffer" / "RWStructuredBuffer" など。</summary>
    public required string Kind { get; init; }

    /// <summary>cbuffer の名前、または変数名。</summary>
    public required string Name { get; init; }

    /// <summary>cbuffer なら Name、そのほかは &lt;&gt; の中の型の名前。</summary>
    public required string TypeName { get; init; }

    public string? Register { get; init; }
    public required string FilePath { get; init; }
    public int Line { get; init; }

    /// <summary>cbuffer に直接書いたメンバ。ConstantBuffer&lt;T&gt; などは null（T の中身を使う）。</summary>
    public List<HlslMember>? Members { get; init; }

    public bool RowMajorDefault { get; init; }

    /// <summary>StructuredBuffer の仲間（詰めて並べる）。false なら定数バッファの規則（16 バイトの区切り）。</summary>
    public bool IsStructured => Kind.Contains("StructuredBuffer", StringComparison.Ordinal);
}

/// <summary>.hlsl / .hlsli 1 つを読んだ結果。</summary>
internal sealed class HlslFile
{
    public required string FilePath { get; init; }
    public List<HlslStruct> Structs { get; } = new();
    public List<HlslBuffer> Buffers { get; } = new();

    /// <summary>static const int N = 3; と #define N 3。</summary>
    public Dictionary<string, long> Constants { get; } = new(StringComparer.Ordinal);

    /// <summary>#include "..." に書いたファイル名。</summary>
    public List<string> Includes { get; } = new();

    public List<HlslBinding> Bindings { get; } = new();
    public List<HlslFunction> Functions { get; } = new();
}

/// <summary>
/// HLSL を、バッファの並びを計算するのに必要なところ（struct・cbuffer・ConstantBuffer&lt;T&gt;・StructuredBuffer&lt;T&gt;・定数）だけ読む。
/// </summary>
/// <remarks>
/// コンパイラではないので、#if は両方の枝を読み、マクロは数を置き換える #define だけ使う。関数の中身は読み飛ばす。
/// #pragma pack_matrix は、そのファイルの中でそれより後ろの宣言にだけ効かせる。
/// </remarks>
internal static class HlslReader
{
    private static readonly HashSet<string> Modifiers = new(StringComparer.Ordinal)
    {
        "precise", "nointerpolation", "linear", "centroid", "noperspective", "sample", "uniform", "const", "volatile",
        "snorm", "unorm", "globallycoherent", "groupshared", "extern", "shared", "in", "out", "inout",
    };

    private static readonly HashSet<string> BufferKinds = new(StringComparer.Ordinal)
    {
        "ConstantBuffer", "StructuredBuffer", "RWStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer", "RasterizerOrderedStructuredBuffer",
    };

    // register を書けるリソースの型（ConstantBuffer・StructuredBuffer の仲間は BufferKinds）。
    private static readonly HashSet<string> ResourceKinds = new(StringComparer.Ordinal)
    {
        "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray", "Texture2DMS", "Texture2DMSArray", "Texture3D", "TextureCube", "TextureCubeArray",
        "Buffer", "ByteAddressBuffer", "RWTexture1D", "RWTexture1DArray", "RWTexture2D", "RWTexture2DArray", "RWTexture3D", "RWBuffer", "RWByteAddressBuffer",
        "RasterizerOrderedTexture2D", "RasterizerOrderedBuffer", "RasterizerOrderedByteAddressBuffer",
        "SamplerState", "SamplerComparisonState", "RaytracingAccelerationStructure", "FeedbackTexture2D", "FeedbackTexture2DArray",
    };

    // 関数の頭に来ても関数の名前ではない言葉。
    private static readonly HashSet<string> NotTypes = new(StringComparer.Ordinal)
    {
        "return", "if", "else", "for", "while", "do", "switch", "case", "struct", "cbuffer", "tbuffer", "typedef", "namespace", "static", "const",
    };

    private static readonly HashSet<string> ParameterModifiers = new(StringComparer.Ordinal)
    {
        "in", "out", "inout", "uniform", "const", "nointerpolation", "linear", "centroid", "noperspective", "sample", "precise",
        "point", "line", "triangle", "lineadj", "triangleadj", "row_major", "column_major", "indices", "vertices", "primitives", "payload",
    };

    private readonly record struct Token(string Text, int Line);

    public static HlslFile Read(string path, string source)
    {
        var file = new HlslFile { FilePath = path };
        var tokens = Tokenize(source, file, out var pragmas);
        var parser = new Parser(file, tokens, pragmas);
        parser.Run();
        return file;
    }

    // ---- 字句 ----

    /// <summary>コメントと文字列を飛ばして字句に分ける。前処理の行はここで読む（pragmas は pack_matrix を書いた行と向き）。</summary>
    private static List<Token> Tokenize(string s, HlslFile file, out List<(int Line, bool RowMajor)> pragmas)
    {
        var tokens = new List<Token>();
        pragmas = new List<(int Line, bool RowMajor)>();
        var line = 1;
        var lineStart = true;
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\n')
            {
                line++;
                lineStart = true;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c) || c == '﻿')
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                i += 2;
                while (i < s.Length && !(s[i] == '*' && i + 1 < s.Length && s[i + 1] == '/'))
                {
                    if (s[i] == '\n')
                    {
                        line++;
                    }

                    i++;
                }

                i += 2;
                continue;
            }

            if (c == '#' && lineStart)
            {
                // 前処理の行（\ で続く行も含む）。
                var text = new StringBuilder();
                var startLine = line;
                while (i < s.Length && s[i] != '\n')
                {
                    if (s[i] == '\\' && i + 1 < s.Length && (s[i + 1] == '\n' || s[i + 1] == '\r'))
                    {
                        i++;
                        while (i < s.Length && s[i] != '\n')
                        {
                            i++;
                        }

                        line++;
                        i++;
                        continue;
                    }

                    if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '/')
                    {
                        while (i < s.Length && s[i] != '\n')
                        {
                            i++;
                        }

                        break;
                    }

                    text.Append(s[i]);
                    i++;
                }

                Preprocess(text.ToString(), startLine, file, pragmas);
                continue;
            }

            lineStart = false;

            if (c == '"')
            {
                i++;
                while (i < s.Length && s[i] != '"' && s[i] != '\n')
                {
                    i += s[i] == '\\' ? 2 : 1;
                }

                i++;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new Token(s.Substring(start, i - start), line));
                continue;
            }

            if (char.IsDigit(c) || (c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                var start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.' || s[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new Token(s.Substring(start, i - start), line));
                continue;
            }

            if (c == ':' && i + 1 < s.Length && s[i + 1] == ':')
            {
                tokens.Add(new Token("::", line));
                i += 2;
                continue;
            }

            tokens.Add(new Token(c.ToString(), line));
            i++;
        }

        return tokens;
    }

    private static readonly Regex DefineNumber = new(@"^#\s*define\s+(\w+)\s+\(?\s*(0x[0-9A-Fa-f]+|\d+)[uUlL]*\s*\)?\s*$", RegexOptions.Compiled);
    private static readonly Regex PackMatrix = new(@"^#\s*pragma\s+pack_matrix\s*\(\s*(row_major|column_major)\s*\)", RegexOptions.Compiled);
    private static readonly Regex Include = new(@"^#\s*include\s*[""<]([^"">]+)["">]", RegexOptions.Compiled);

    private static void Preprocess(string text, int line, HlslFile file, List<(int Line, bool RowMajor)> pragmas)
    {
        text = text.Trim();
        if (DefineNumber.Match(text) is { Success: true } define && ParseInteger(define.Groups[2].Value) is { } value)
        {
            file.Constants.TryAdd(define.Groups[1].Value, value);
        }
        else if (PackMatrix.Match(text) is { Success: true } pack)
        {
            pragmas.Add((line, pack.Groups[1].Value == "row_major"));
        }
        else if (Include.Match(text) is { Success: true } include)
        {
            file.Includes.Add(include.Groups[1].Value);
        }
    }

    internal static long? ParseInteger(string text)
    {
        text = text.TrimEnd('u', 'U', 'l', 'L');
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var hex) ? hex : null;
        }

        return long.TryParse(text, out var value) ? value : null;
    }

    // ---- 構文 ----

    private sealed class Parser
    {
        private readonly HlslFile file;
        private readonly List<Token> t;
        private readonly List<(int Line, bool RowMajor)> pragmas;
        private int i;

        public Parser(HlslFile file, List<Token> tokens, List<(int Line, bool RowMajor)> pragmas)
        {
            this.file = file;
            t = tokens;
            this.pragmas = pragmas;
        }

        private string At(int k) => i + k < t.Count ? t[i + k].Text : "";

        private int LineAt(int k) => i + k < t.Count ? t[i + k].Line : 0;

        /// <summary>その行での #pragma pack_matrix（無ければ HLSL の既定の column_major）。</summary>
        private bool RowMajorAt(int line)
        {
            var rowMajor = false;
            foreach (var (pragmaLine, value) in pragmas)
            {
                if (pragmaLine < line)
                {
                    rowMajor = value;
                }
            }

            return rowMajor;
        }

        public void Run()
        {
            while (i < t.Count)
            {
                var word = At(0);
                if (word == "struct" && IsIdentifier(At(1)) && At(2) == "{")
                {
                    ParseStruct();
                }
                else if ((word == "cbuffer" || word == "tbuffer") && IsIdentifier(At(1)))
                {
                    ParseCBuffer();
                }
                else if (BufferKinds.Contains(word) && At(1) == "<")
                {
                    ParseTemplatedBuffer();
                }
                else if (ResourceKinds.Contains(word) && (At(1) == "<" || IsIdentifier(At(1))))
                {
                    ParseResource();
                }
                else if (IsIdentifier(word) && !NotTypes.Contains(word) && IsIdentifier(At(1)) && At(2) == "(")
                {
                    ParseFunction();
                }
                else if (word == "static" && At(1) == "const")
                {
                    ParseConstant();
                }
                else if (word == "namespace" && IsIdentifier(At(1)) && At(2) == "{")
                {
                    i += 3;
                }
                else if (word == "{")
                {
                    SkipBalanced("{", "}");
                }
                else if (word == "(")
                {
                    SkipBalanced("(", ")");
                }
                else
                {
                    i++;
                }
            }
        }

        private void SkipBalanced(string open, string close)
        {
            var depth = 0;
            while (i < t.Count)
            {
                if (t[i].Text == open)
                {
                    depth++;
                }
                else if (t[i].Text == close && --depth == 0)
                {
                    i++;
                    return;
                }

                i++;
            }
        }

        private void ParseStruct()
        {
            var line = LineAt(0);
            var structure = new HlslStruct { Name = At(1), FilePath = file.FilePath, Line = line, RowMajorDefault = RowMajorAt(line) };
            i += 3;
            ParseMembers(structure.Members);
            file.Structs.Add(structure);
        }

        private void ParseCBuffer()
        {
            var kind = At(0);
            var name = At(1);
            var line = LineAt(0);
            i += 2;
            var register = ParseRegister(out var space);
            if (At(0) != "{")
            {
                return;
            }

            i++;
            var members = new List<HlslMember>();
            ParseMembers(members);
            AddBinding(kind, name, kind == "tbuffer" ? 't' : 'b', register, space, 1, line, members.Select(m => m.Name));
            file.Buffers.Add(new HlslBuffer
            {
                Kind = kind,
                Name = name,
                TypeName = name,
                Register = register,
                FilePath = file.FilePath,
                Line = line,
                Members = members,
                RowMajorDefault = RowMajorAt(line),
            });
        }

        /// <summary>ConstantBuffer&lt;T&gt; name : register(b0); と StructuredBuffer&lt;T&gt; name : register(t0);</summary>
        private void ParseTemplatedBuffer()
        {
            var kind = At(0);
            var line = LineAt(0);
            i += 2;
            var typeName = new StringBuilder();
            while (i < t.Count && At(0) != ">" && At(0) != ";")
            {
                typeName.Append(At(0));
                i++;
            }

            i++;
            if (!IsIdentifier(At(0)))
            {
                return;
            }

            var name = At(0);
            i++;
            var count = ParseArrayCount();
            var register = ParseRegister(out var space);
            if (At(0) != ";")
            {
                // 関数の引数など、宣言ではない。
                return;
            }

            var registerClass = kind == "ConstantBuffer" ? 'b' : kind.StartsWith("RW", StringComparison.Ordinal) || kind.StartsWith("Append", StringComparison.Ordinal)
                || kind.StartsWith("Consume", StringComparison.Ordinal) || kind.StartsWith("RasterizerOrdered", StringComparison.Ordinal) ? 'u' : 't';
            AddBinding($"{kind}<{typeName}>", name, registerClass, register, space, count, line, Array.Empty<string>());

            file.Buffers.Add(new HlslBuffer
            {
                Kind = kind,
                Name = name,
                TypeName = typeName.ToString(),
                Register = register,
                FilePath = file.FilePath,
                Line = line,
                RowMajorDefault = RowMajorAt(line),
            });
        }

        /// <summary>": register(b0, space1)" を読む（無ければ null）。</summary>
        private string? ParseRegister(out long space)
        {
            space = 0;
            if (At(0) == ":" && At(1) == "register" && At(2) == "(")
            {
                i += 3;
                var register = At(0);
                while (i < t.Count && At(0) != ")")
                {
                    if (At(0).StartsWith("space", StringComparison.Ordinal) && long.TryParse(At(0).AsSpan(5), out var value))
                    {
                        space = value;
                    }

                    i++;
                }

                i++;
                return register;
            }

            return null;
        }

        /// <summary>"[4]" → 4、"[]" → null（上限なし）、無ければ 1。</summary>
        private long? ParseArrayCount()
        {
            if (At(0) != "[")
            {
                return 1;
            }

            var expression = new List<string>();
            i++;
            while (i < t.Count && At(0) != "]")
            {
                expression.Add(At(0));
                i++;
            }

            i++;
            return expression.Count == 0 ? null : Evaluate(expression, file.Constants) ?? 1;
        }

        private void AddBinding(string kind, string name, char registerClass, string? register, long space, long? count, int line, IEnumerable<string> members)
        {
            long? index = null;
            if (register is { Length: > 1 } && long.TryParse(register.AsSpan(1), out var parsed))
            {
                registerClass = char.ToLowerInvariant(register[0]);
                index = parsed;
            }

            file.Bindings.Add(new HlslBinding
            {
                Kind = kind,
                Name = name,
                Class = registerClass,
                Index = index,
                Space = space,
                Count = count,
                MemberNames = members.ToList(),
                FilePath = file.FilePath,
                Line = line,
            });
        }

        /// <summary>Texture2D&lt;float4&gt; gTexture : register(t0); / SamplerState gSampler : register(s0);</summary>
        private void ParseResource()
        {
            var kind = new StringBuilder(At(0));
            var line = LineAt(0);
            i++;
            if (At(0) == "<")
            {
                var depth = 0;
                while (i < t.Count)
                {
                    kind.Append(At(0));
                    if (At(0) == "<")
                    {
                        depth++;
                    }
                    else if (At(0) == ">" && --depth == 0)
                    {
                        i++;
                        break;
                    }

                    i++;
                }
            }

            if (!IsIdentifier(At(0)))
            {
                return;
            }

            var name = At(0);
            i++;
            var count = ParseArrayCount();
            var register = ParseRegister(out var space);
            if (At(0) != ";")
            {
                return;
            }

            var text = kind.ToString();
            var registerClass = text.StartsWith("Sampler", StringComparison.Ordinal) ? 's'
                : text.StartsWith("RW", StringComparison.Ordinal) || text.StartsWith("RasterizerOrdered", StringComparison.Ordinal) ? 'u'
                : 't';
            AddBinding(text, name, registerClass, register, space, count, line, Array.Empty<string>());
        }

        /// <summary>float4 main(VSOutput input) : SV_TARGET { … } の形。中身は名前だけ控える。</summary>
        private void ParseFunction()
        {
            var line = LineAt(0);
            var returnType = At(0);
            var name = At(1);
            i += 2;

            // 引数（, で分ける。かっこの中の , では分けない）。
            var parameters = new List<List<Token>> { new() };
            var depth = 0;
            while (i < t.Count)
            {
                var text = At(0);
                if (text is "(" or "<" or "[")
                {
                    depth++;
                    if (depth == 1 && text == "(")
                    {
                        i++;
                        continue;
                    }
                }
                else if (text is ")" or ">" or "]")
                {
                    depth--;
                    if (depth == 0 && text == ")")
                    {
                        i++;
                        break;
                    }
                }
                else if (text == "," && depth == 1)
                {
                    parameters.Add(new List<Token>());
                    i++;
                    continue;
                }

                parameters[parameters.Count - 1].Add(t[i]);
                i++;
            }

            string? semantic = null;
            if (At(0) == ":" && IsIdentifier(At(1)))
            {
                semantic = At(1);
                i += 2;
            }

            if (At(0) != "{")
            {
                // 宣言だけ（本体は後ろ）。
                return;
            }

            var function = new HlslFunction { Name = name, ReturnType = returnType, ReturnSemantic = semantic, FilePath = file.FilePath, Line = line };
            foreach (var parameter in parameters)
            {
                if (ParseParameter(parameter) is { } parsed)
                {
                    function.Parameters.Add(parsed);
                }
            }

            depth = 0;
            while (i < t.Count)
            {
                var text = At(0);
                if (text == "{")
                {
                    depth++;
                }
                else if (text == "}" && --depth == 0)
                {
                    i++;
                    break;
                }
                else if (IsIdentifier(text))
                {
                    function.Identifiers.Add(text);
                }

                i++;
            }

            file.Functions.Add(function);
        }

        private static HlslParameter? ParseParameter(List<Token> s)
        {
            var k = 0;
            var isOut = false;
            var isIn = true;
            while (k < s.Count && ParameterModifiers.Contains(s[k].Text))
            {
                if (s[k].Text == "out")
                {
                    isOut = true;
                    isIn = false;
                }
                else if (s[k].Text == "inout")
                {
                    isOut = true;
                }

                k++;
            }

            if (k >= s.Count || !IsIdentifier(s[k].Text))
            {
                return null;
            }

            var type = new StringBuilder(s[k].Text);
            k++;
            if (k < s.Count && s[k].Text == "<")
            {
                while (k < s.Count && s[k].Text != ">")
                {
                    type.Append(s[k].Text);
                    k++;
                }

                type.Append('>');
                k++;
            }

            if (k >= s.Count || !IsIdentifier(s[k].Text))
            {
                return null;
            }

            var name = s[k].Text;
            string? semantic = null;
            for (k++; k < s.Count; k++)
            {
                if (s[k].Text == ":" && k + 1 < s.Count && IsIdentifier(s[k + 1].Text))
                {
                    semantic = s[k + 1].Text;
                    break;
                }
            }

            return new HlslParameter { TypeName = type.ToString(), Name = name, Semantic = semantic, IsOut = isOut, IsIn = isIn };
        }

        private void ParseConstant()
        {
            // static const int N = 3;   static const uint N = 4u;
            var start = i;
            i += 2;
            while (Modifiers.Contains(At(0)))
            {
                i++;
            }

            if (At(0) is "int" or "uint" or "dword" or "int32_t" or "uint32_t" && IsIdentifier(At(1)) && At(2) == "=")
            {
                var name = At(1);
                i += 3;
                var expression = new List<string>();
                while (i < t.Count && At(0) != ";")
                {
                    expression.Add(At(0));
                    i++;
                }

                if (Evaluate(expression, file.Constants) is { } value)
                {
                    file.Constants.TryAdd(name, value);
                }
            }

            if (i == start)
            {
                i++;
            }
        }

        /// <summary>"{" の後ろから、対応する "}" と続く ";" までのメンバを読む。</summary>
        private void ParseMembers(List<HlslMember> members)
        {
            while (i < t.Count && At(0) != "}")
            {
                // 1 つの文（; まで。括弧の中の ; は文の終わりにしない）。
                var statement = new List<Token>();
                var depth = 0;
                while (i < t.Count)
                {
                    var text = At(0);
                    if (depth == 0 && (text == ";" || text == "}"))
                    {
                        break;
                    }

                    if (text is "(" or "[" or "{")
                    {
                        depth++;
                    }
                    else if (text is ")" or "]" or "}")
                    {
                        depth--;
                    }

                    statement.Add(t[i]);
                    i++;
                }

                if (At(0) == ";")
                {
                    i++;
                }

                ParseMember(statement, members);
            }

            // "}" と、あれば ";"
            i++;
            if (At(0) == ";")
            {
                i++;
            }
        }

        private void ParseMember(List<Token> s, List<HlslMember> members)
        {
            var k = 0;
            bool? rowMajor = null;
            while (k < s.Count)
            {
                var word = s[k].Text;
                if (word == "static" || word == "typedef")
                {
                    // static は cbuffer・struct の中身に含まれない。
                    return;
                }

                if (word == "row_major" || word == "column_major")
                {
                    rowMajor = word == "row_major";
                }
                else if (!Modifiers.Contains(word))
                {
                    break;
                }

                k++;
            }

            if (k >= s.Count || !IsIdentifier(s[k].Text) || s[k].Text == "struct")
            {
                return;
            }

            // 型（vector<float, 3> のような <> も含める）。
            var type = new StringBuilder(s[k].Text);
            k++;
            if (k < s.Count && s[k].Text == "<")
            {
                while (k < s.Count && s[k].Text != ">")
                {
                    type.Append(s[k].Text);
                    k++;
                }

                type.Append('>');
                k++;
            }

            // 宣言子（, 区切り）。
            while (k < s.Count)
            {
                if (!IsIdentifier(s[k].Text))
                {
                    return;
                }

                var member = new HlslMember { TypeName = type.ToString(), Name = s[k].Text, Line = s[k].Line, RowMajor = rowMajor };
                k++;
                if (k < s.Count && s[k].Text == "(")
                {
                    // 構造体の中の関数。
                    return;
                }

                while (k < s.Count && s[k].Text == "[")
                {
                    var dimension = new List<string>();
                    k++;
                    while (k < s.Count && s[k].Text != "]")
                    {
                        dimension.Add(s[k].Text);
                        k++;
                    }

                    k++;
                    member.ArrayDimensions.Add(dimension);
                }

                // ": packoffset(c4.w)" / ": SEMANTIC" / "= 初期値"
                while (k < s.Count && s[k].Text != ",")
                {
                    if (s[k].Text == "packoffset" && k + 2 < s.Count && s[k + 1].Text == "(")
                    {
                        member.PackOffset = ParsePackOffset(s, k + 2);
                    }
                    else if (s[k].Text == ":" && k + 1 < s.Count && IsIdentifier(s[k + 1].Text) && s[k + 1].Text is not ("packoffset" or "register"))
                    {
                        member.Semantic = s[k + 1].Text;
                    }

                    if (s[k].Text is "(" or "{")
                    {
                        // 初期値の中の , で宣言子を切らないように。
                        var open = s[k].Text;
                        var close = open == "(" ? ")" : "}";
                        var depth = 0;
                        while (k < s.Count)
                        {
                            if (s[k].Text == open)
                            {
                                depth++;
                            }
                            else if (s[k].Text == close && --depth == 0)
                            {
                                break;
                            }

                            k++;
                        }
                    }

                    k++;
                }

                members.Add(member);
                k++;
            }
        }

        /// <summary>packoffset(c4.w) → 4 * 16 + 3 * 4 バイト。</summary>
        private static long? ParsePackOffset(List<Token> s, int k)
        {
            if (k >= s.Count)
            {
                return null;
            }

            var register = s[k].Text;
            if (register.Length < 2 || register[0] != 'c' || !long.TryParse(register.AsSpan(1), out var index))
            {
                return null;
            }

            var component = 0;
            if (k + 2 < s.Count && s[k + 1].Text == "." && s[k + 2].Text.Length > 0)
            {
                component = "xyzw".IndexOf(s[k + 2].Text[0]);
                if (component < 0)
                {
                    component = "rgba".IndexOf(s[k + 2].Text[0]);
                }
            }

            return index * 16 + Math.Max(component, 0) * 4;
        }
    }

    public static bool IsIdentifier(string text) => text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_');

    // ---- 配列の大きさの式（N、N * 2、(A + B) など） ----

    public static long? Evaluate(List<string> tokens, IReadOnlyDictionary<string, long> constants)
    {
        var position = 0;
        var value = Sum(tokens, ref position, constants);
        return position == tokens.Count ? value : null;
    }

    private static long? Sum(List<string> s, ref int p, IReadOnlyDictionary<string, long> constants)
    {
        var left = Product(s, ref p, constants);
        while (left is not null && p < s.Count && s[p] is "+" or "-")
        {
            var op = s[p++];
            var right = Product(s, ref p, constants);
            left = right is null ? null : op == "+" ? left + right : left - right;
        }

        return left;
    }

    private static long? Product(List<string> s, ref int p, IReadOnlyDictionary<string, long> constants)
    {
        var left = Atom(s, ref p, constants);
        while (left is not null && p < s.Count && s[p] is "*" or "/")
        {
            var op = s[p++];
            var right = Atom(s, ref p, constants);
            left = right is null || (op == "/" && right == 0) ? null : op == "*" ? left * right : left / right;
        }

        return left;
    }

    private static long? Atom(List<string> s, ref int p, IReadOnlyDictionary<string, long> constants)
    {
        if (p >= s.Count)
        {
            return null;
        }

        var token = s[p++];
        if (token == "(")
        {
            var value = Sum(s, ref p, constants);
            if (p < s.Count && s[p] == ")")
            {
                p++;
                return value;
            }

            return null;
        }

        if (char.IsDigit(token[0]))
        {
            return ParseInteger(token);
        }

        return constants.TryGetValue(token, out var constant) ? constant : null;
    }
}
