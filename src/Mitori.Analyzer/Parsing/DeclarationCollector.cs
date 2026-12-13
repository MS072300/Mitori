using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Protocol.Symbols;

namespace Mitori.Analyzer.Parsing;

/// <summary>
/// 解析したファイル自身（メインファイル）に書かれている宣言を集める。
/// 名前空間とクラスの中には潜るが、関数の本体には潜らない（ローカル変数は参照の追跡で扱う）。
/// </summary>
internal static class DeclarationCollector
{
    public static void Collect(CXTranslationUnit translationUnit, SourceTextCache text, List<SymbolInfo> output, CancellationToken cancellationToken)
    {
        ClangInterop.VisitChildren(translationUnit.Cursor, (cursor, parent) =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            // #include されたヘッダの中身は、そのヘッダを解析したときに集める。
            if (!cursor.Location.IsFromMainFile)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            var kind = SymbolFactory.ToSymbolKind(cursor.Kind);
            if (kind != SymbolKind.Unknown)
            {
                output.Add(SymbolFactory.Create(cursor, kind, text));
            }

            return ShouldRecurse(cursor.Kind)
                ? CXChildVisitResult.CXChildVisit_Recurse
                : CXChildVisitResult.CXChildVisit_Continue;
        });
    }

    /// <summary>中に宣言を含みうる「入れ物」だけ潜る。</summary>
    private static bool ShouldRecurse(CXCursorKind kind) => kind switch
    {
        CXCursorKind.CXCursor_Namespace => true,
        CXCursorKind.CXCursor_ClassDecl => true,
        CXCursorKind.CXCursor_StructDecl => true,
        CXCursorKind.CXCursor_UnionDecl => true,
        CXCursorKind.CXCursor_EnumDecl => true,
        CXCursorKind.CXCursor_ClassTemplate => true,
        CXCursorKind.CXCursor_ClassTemplatePartialSpecialization => true,
        CXCursorKind.CXCursor_LinkageSpec => true, // extern "C" { ... }
        CXCursorKind.CXCursor_UnexposedDecl => true,
        _ => false,
    };
}

/// <summary>カーソル（宣言）から SymbolInfo を作る。</summary>
internal static class SymbolFactory
{
    public static SymbolInfo Create(CXCursor cursor, SymbolKind kind, SourceTextCache text)
    {
        var name = ClangInterop.Take(cursor.Spelling);
        var qualifiedName = ClangInterop.Take(cursor.QualifiedName);
        var parent = cursor.SemanticParent;

        return new SymbolInfo
        {
            Usr = ClangInterop.Take(cursor.Usr),
            Name = name,
            QualifiedName = string.IsNullOrEmpty(qualifiedName) ? name : qualifiedName,
            Kind = kind,
            Location = ClangInterop.ToLocation(cursor.Location, text),
            IsDefinition = cursor.IsDefinition,
            ParentUsr = parent.IsNull || parent.IsTranslationUnit ? null : ClangInterop.Take(parent.Usr),
        };
    }

    public static SymbolKind ToSymbolKind(CXCursorKind kind) => kind switch
    {
        CXCursorKind.CXCursor_Namespace => SymbolKind.Namespace,
        CXCursorKind.CXCursor_ClassDecl => SymbolKind.Class,
        CXCursorKind.CXCursor_StructDecl => SymbolKind.Struct,
        CXCursorKind.CXCursor_UnionDecl => SymbolKind.Union,
        CXCursorKind.CXCursor_EnumDecl => SymbolKind.Enum,
        CXCursorKind.CXCursor_EnumConstantDecl => SymbolKind.EnumConstant,
        CXCursorKind.CXCursor_FunctionDecl => SymbolKind.Function,
        CXCursorKind.CXCursor_CXXMethod => SymbolKind.Method,
        CXCursorKind.CXCursor_Constructor => SymbolKind.Constructor,
        CXCursorKind.CXCursor_Destructor => SymbolKind.Destructor,
        CXCursorKind.CXCursor_ConversionFunction => SymbolKind.ConversionFunction,
        CXCursorKind.CXCursor_FieldDecl => SymbolKind.Field,
        CXCursorKind.CXCursor_VarDecl => SymbolKind.Variable,
        CXCursorKind.CXCursor_ParmDecl => SymbolKind.Parameter,
        CXCursorKind.CXCursor_TypedefDecl => SymbolKind.Typedef,
        CXCursorKind.CXCursor_TypeAliasDecl => SymbolKind.TypeAlias,
        CXCursorKind.CXCursor_ClassTemplate => SymbolKind.ClassTemplate,
        CXCursorKind.CXCursor_ClassTemplatePartialSpecialization => SymbolKind.ClassTemplatePartialSpecialization,
        CXCursorKind.CXCursor_FunctionTemplate => SymbolKind.FunctionTemplate,
        CXCursorKind.CXCursor_MacroDefinition => SymbolKind.Macro,
        _ => SymbolKind.Unknown,
    };
}
