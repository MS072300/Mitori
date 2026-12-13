using System.Diagnostics;
using ClangSharp.Interop;
using Mitori.Analyzer.Calls;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol.Metrics;

namespace Mitori.Analyzer.Flow;

/// <summary>
/// 関数の複雑さ。循環的複雑度（McCabe）= 1 + 分岐の数。入れ子の深さ、行数も数える。
/// </summary>
/// <remarks>
/// 分岐として数えるもの: if・for・while・do・範囲 for・case（default は数えない）・catch・条件演算子 ?:・&amp;&amp;・||。
/// &amp;&amp; と || を数えるのは、if (a &amp;&amp; b) が「a が偽」「b が偽」の 2 通りで抜けるため（多くのツールと同じ数え方）。
/// 関数の中のラムダ式の分岐も、外側の関数に数える。
/// </remarks>
internal static class FunctionMetricsCalculator
{
    public static FunctionMetricsResult Build(TranslationUnitCache cache, FunctionMetricsRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new FunctionMetricsResult();
        try
        {
            var acquired = cache.Acquire(request.Parse);
            if (!acquired.Succeeded)
            {
                result.Message = acquired.FailureMessage;
                return result;
            }

            var text = new SourceTextCache(acquired.FilePath, request.Parse.UnsavedContent);
            result.ParseErrorCount = TranslationUnitParser.CountErrors(acquired.TranslationUnit);
            foreach (var function in DefinitionsInMainFile(acquired.TranslationUnit))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Measure(function, text) is { } metrics)
                {
                    result.Functions.Add(metrics);
                }
            }

            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>今のファイルに本体を書いている関数（クラスの中で定義しているメンバ関数も含む）。書いてある順。</summary>
    public static List<CXCursor> DefinitionsInMainFile(CXTranslationUnit translationUnit)
    {
        var found = new List<CXCursor>();
        ClangInterop.VisitChildren(translationUnit.Cursor, (cursor, parent) =>
        {
            if (!cursor.Location.IsFromMainFile)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_Namespace:
                case CXCursorKind.CXCursor_LinkageSpec:
                case var kind when ClassIndex.IsClassKind(kind):
                    return CXChildVisitResult.CXChildVisit_Recurse;

                case var kind when FunctionModel.IsFunctionKind(kind):
                    if (cursor.IsDefinition && BodyOf(cursor) is not null)
                    {
                        found.Add(cursor);
                    }

                    return CXChildVisitResult.CXChildVisit_Continue;

                default:
                    return CXChildVisitResult.CXChildVisit_Continue;
            }
        });

        return found;
    }

    /// <summary>関数の本体（{ … }）。宣言だけなら null。</summary>
    public static CXCursor? BodyOf(CXCursor function)
    {
        CXCursor? body = null;
        ClangInterop.VisitChildren(function, (cursor, parent) =>
        {
            if (cursor.Kind is CXCursorKind.CXCursor_CompoundStmt or CXCursorKind.CXCursor_CXXTryStmt)
            {
                body = cursor;
            }

            return CXChildVisitResult.CXChildVisit_Continue;
        });

        return body;
    }

    public static FunctionMetrics? Measure(CXCursor function, SourceTextCache text)
    {
        if (BodyOf(function) is not { } body)
        {
            return null;
        }

        var model = FunctionModel.From(function, ClangInterop.Take(function.Usr), isDefinition: true, text);
        var counter = new Counter();
        counter.Visit(body, depth: 0);

        body.Extent.Start.GetFileLocation(out _, out var startLine, out _, out _);
        body.Extent.End.GetFileLocation(out _, out var endLine, out _, out _);
        return new FunctionMetrics
        {
            Name = model.Name,
            Signature = model.Signature,
            Location = ClangInterop.ToLocation(function.Location, text),
            Complexity = 1 + counter.Decisions,
            MaxNesting = counter.MaxNesting,
            Lines = (int)(endLine - startLine + 1),
            Parameters = function.NumArguments < 0 ? 0 : function.NumArguments,
            Returns = counter.Returns,
        };
    }

    private sealed class Counter
    {
        public int Decisions { get; private set; }
        public int MaxNesting { get; private set; }
        public int Returns { get; private set; }

        public void Visit(CXCursor cursor, int depth)
        {
            ClangInterop.VisitChildren(cursor, (child, parent) =>
            {
                var nested = depth;
                switch (child.Kind)
                {
                    case CXCursorKind.CXCursor_IfStmt:
                    case CXCursorKind.CXCursor_ForStmt:
                    case CXCursorKind.CXCursor_WhileStmt:
                    case CXCursorKind.CXCursor_DoStmt:
                    case CXCursorKind.CXCursor_CXXForRangeStmt:
                    case CXCursorKind.CXCursor_CXXCatchStmt:
                        Decisions++;
                        nested = depth + 1;
                        break;

                    case CXCursorKind.CXCursor_SwitchStmt:
                    case CXCursorKind.CXCursor_CXXTryStmt:
                        nested = depth + 1;
                        break;

                    case CXCursorKind.CXCursor_CaseStmt:
                    case CXCursorKind.CXCursor_ConditionalOperator:
                        Decisions++;
                        break;

                    case CXCursorKind.CXCursor_BinaryOperator:
                        if (child.BinaryOperatorKind is CXBinaryOperatorKind.CXBinaryOperator_LAnd or CXBinaryOperatorKind.CXBinaryOperator_LOr)
                        {
                            Decisions++;
                        }

                        break;

                    case CXCursorKind.CXCursor_ReturnStmt:
                        Returns++;
                        break;
                }

                // else if は if の中の if だが、書いた人の感覚では同じ深さなので、深くしない。
                if (child.Kind == CXCursorKind.CXCursor_IfStmt && parent.Kind == CXCursorKind.CXCursor_IfStmt)
                {
                    nested = depth;
                }

                MaxNesting = Math.Max(MaxNesting, nested);
                Visit(child, nested);
                return CXChildVisitResult.CXChildVisit_Continue;
            });
        }
    }
}
