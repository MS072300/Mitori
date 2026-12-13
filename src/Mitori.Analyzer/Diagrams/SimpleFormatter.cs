using System.Text.RegularExpressions;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;

namespace Mitori.Analyzer.Diagrams;

/// <summary>
/// クラス図の「しくみ」表示の書き方。仕組みを読むのに要らない細部（名前空間・const・ポインタの種類・引数の型）を省く。
/// </summary>
/// <remarks>
/// 例:
///   std::vector&lt;std::unique_ptr&lt;Enemy&gt;&gt; enemies_   → enemies_ : Enemy[]
///   KamataEngine::WorldTransform* transform_          → transform_ : WorldTransform
///   std::map&lt;std::string, int&gt; scores_                → scores_ : string→int
///   virtual void Update(float dt) const override      → Update(dt) override
/// 「ポインタで持つか、値で持つか」は線の種類（白ひし形 / 黒ひし形）で分かるので、文字では省く。
/// </remarks>
internal static partial class SimpleFormatter
{
    private static readonly HashSet<string> ListLike = new(StringComparer.Ordinal)
    {
        "vector", "list", "deque", "array", "set", "unordered_set", "multiset", "span", "forward_list", "queue", "stack", "priority_queue",
    };

    private static readonly HashSet<string> MapLike = new(StringComparer.Ordinal)
    {
        "map", "unordered_map", "multimap", "unordered_multimap",
    };

    public static string FormatType(CXType type) => Format(type, 0);

    /// <summary>例: "+ Update(dt) override"、"+ Draw() = 0"、"+ static Create(model, pos)"</summary>
    public static string FormatMethod(CXCursor method, string access, bool isOverride)
    {
        var parameters = new List<string>();
        var count = method.NumArguments;
        for (var i = 0; i < count; i++)
        {
            var argument = method.GetArgument((uint)i);
            var name = ClangInterop.Take(argument.Spelling);

            // 名前の無い引数は、型で代わりにする。
            parameters.Add(string.IsNullOrEmpty(name) ? FormatType(argument.Type) : name);
        }

        var suffix = method.CXXMethod_IsPureVirtual ? " = 0" : isOverride ? " override" : "";
        var staticWord = method.CXXMethod_IsStatic ? "static " : "";
        return $"{access} {staticWord}{ClangInterop.Take(method.Spelling)}({string.Join(", ", parameters)}){suffix}";
    }

    /// <summary>
    /// 「しくみ」表示では出さない関数。仕組みの理解には関係が薄く、数だけ多いもの。
    /// デストラクタ、= default / = delete（コピー禁止の宣言など）、代入演算子。
    /// </summary>
    public static bool IsNoiseMethod(CXCursor method)
    {
        if (method.Kind == CXCursorKind.CXCursor_Destructor)
        {
            return true;
        }

        if (method.Kind is CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Constructor
            && (clang.CXXMethod_isDeleted(method) != 0 || clang.CXXMethod_isDefaulted(method) != 0))
        {
            return true;
        }

        return ClangInterop.Take(method.Spelling) == "operator=";
    }

    private static string Format(CXType type, int depth)
    {
        if (depth > 8)
        {
            return StripSpelling(ClangInterop.Take(type.Spelling));
        }

        switch (type.kind)
        {
            // ポインタ・参照は省く（線の種類で分かる）。
            case CXTypeKind.CXType_Pointer:
            case CXTypeKind.CXType_LValueReference:
            case CXTypeKind.CXType_RValueReference:
                return Format(type.PointeeType, depth + 1);

            case CXTypeKind.CXType_ConstantArray:
            case CXTypeKind.CXType_IncompleteArray:
                return Format(type.ElementType, depth + 1) + "[]";

            // std::vector<int> と書いたときの「std::」付きの型。中身を見る。
            case CXTypeKind.CXType_Elaborated:
                return Format(type.NamedType, depth + 1);

            // 別名（std::string、using EnemyList = … など）は、書かれた名前のまま使う。
            // 中身まで展開すると basic_string<char, char_traits<char>, …> のように読めなくなるため。
            case CXTypeKind.CXType_Typedef:
                return StripSpelling(ClangInterop.Take(type.Spelling));
        }

        // テンプレートの特殊化（std::vector<Enemy> など）は、テンプレートの名前で書き方を変える。
        var argumentCount = clang.Type_getNumTemplateArguments(type);
        var declaration = type.Declaration;
        if (argumentCount > 0 && !declaration.IsNull)
        {
            var template = declaration.SpecializedCursorTemplate;
            var name = ClangInterop.Take((template.IsNull ? declaration : template).Spelling);
            var arguments = new List<string>();
            for (var i = 0; i < argumentCount; i++)
            {
                var argument = clang.Type_getTemplateArgumentAsType(type, (uint)i);
                if (argument.kind != CXTypeKind.CXType_Invalid)
                {
                    arguments.Add(Format(argument, depth + 1));
                }
            }

            if (arguments.Count > 0)
            {
                if (name.IndexOf("ptr", StringComparison.OrdinalIgnoreCase) >= 0 || name is "optional" or "atomic" or "reference_wrapper")
                {
                    // unique_ptr<Enemy> / ComPtr<ID3D12Device> → Enemy / ID3D12Device
                    return arguments[0];
                }

                if (ListLike.Contains(name))
                {
                    return arguments[0] + "[]";
                }

                if (MapLike.Contains(name) && arguments.Count >= 2)
                {
                    return $"{arguments[0]}→{arguments[1]}";
                }

                if (name == "basic_string")
                {
                    return "string";
                }

                return $"{name}<{string.Join(", ", arguments)}>";
            }
        }

        return StripSpelling(ClangInterop.Take(type.Spelling));
    }

    /// <summary>"const KamataEngine::Vector3" → "Vector3"。名前空間・const・struct などの語を落とす。</summary>
    private static string StripSpelling(string spelling)
    {
        var text = QualifierPattern().Replace(spelling, "");
        text = NamespacePattern().Replace(text, "");
        return text.Replace(" *", "").Replace("*", "").Replace(" &", "").Replace("&", "").Trim();
    }

    [GeneratedRegex(@"\b(const|volatile|struct|class|enum|union)\s+")]
    private static partial Regex QualifierPattern();

    [GeneratedRegex(@"\b[A-Za-z_]\w*::")]
    private static partial Regex NamespacePattern();
}
