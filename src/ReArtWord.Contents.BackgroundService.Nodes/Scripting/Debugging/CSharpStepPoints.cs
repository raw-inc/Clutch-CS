using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ReArtWord.Contents.BackgroundService.Nodes.Scripting.Debugging;

/// <summary>デバッグ版だけに停止点を挿入します。通常のアセンブリや解析用の構文木は変更しません。</summary>
internal sealed class CSharpStepPoints(SemanticModel model) : CSharpSyntaxRewriter
{
    /// <summary>追加する呼び出しは BCL のデリゲートだけを使い、製品 DLL をスクリプトに公開しません。</summary>
    /// <returns>元のファイル名と行を維持したデバッグ用コンパイルです。</returns>
    internal static CSharpCompilation Instrument(CSharpCompilation compilation)
    {
        CSharpCompilation result = compilation.WithOptions(compilation.Options.WithOptimizationLevel(OptimizationLevel.Debug));
        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            CSharpStepPoints points = new(compilation.GetSemanticModel(tree));
            SyntaxNode root = points.Visit(tree.GetRoot());
            result = result.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(root, tree.Options));
        }
        return result;
    }

    /// <summary>ブロック直下の文の直前にだけ停止点を置き、制御構造や式の評価順を変えません。</summary>
    /// <returns>子ブロックも含めて停止位置を付けたブロックです。</returns>
    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        List<StatementSyntax> statements = [];
        foreach (StatementSyntax original in node.Statements)
        {
            StatementSyntax visited = (StatementSyntax)Visit(original)!;
            if (original is not (LocalFunctionStatementSyntax or BlockSyntax or EmptyStatementSyntax or LabeledStatementSyntax))
            {
                StatementSyntax point = Point(original);
                statements.Add(point.WithLeadingTrivia(visited.GetLeadingTrivia()));
                visited = visited.WithoutLeadingTrivia();
            }
            statements.Add(visited);
        }
        return node.WithStatements(SyntaxFactory.List(statements));
    }

    /// <summary>確実に代入済みの値だけを渡します。プロパティや任意の ToString は評価しません。</summary>
    /// <returns>子プロセスに登録した停止関数を呼び出す文です。</returns>
    private StatementSyntax Point(StatementSyntax statement)
    {
        FileLinePositionSpan span = statement.GetLocation().GetMappedLineSpan();
        DataFlowAnalysis? data = model.AnalyzeDataFlow(statement);
        HashSet<ISymbol> assigned = new(data?.DefinitelyAssignedOnEntry ?? [], SymbolEqualityComparer.Default);
        ISymbol? method = model.GetEnclosingSymbol(statement.SpanStart);
        string[] names = model.LookupSymbols(statement.SpanStart)
            .Where(symbol => symbol.CanBeReferencedByName && SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, method)
                && symbol is ILocalSymbol { Type: { IsRefLikeType: false, SpecialType: not SpecialType.None } } or IParameterSymbol { Type: { IsRefLikeType: false, SpecialType: not SpecialType.None } }
                && assigned.Contains(symbol))
            .Select(symbol => symbol.Name).Distinct(StringComparer.Ordinal).Take(32).ToArray();
        string labels = string.Join(",", names.Select(name => SymbolDisplay.FormatLiteral(name, true)));
        string values = string.Join(",", names.Select(name => "@" + name));
        string path = SymbolDisplay.FormatLiteral(statement.SyntaxTree.FilePath, true);
        string line = (span.StartLinePosition.Line + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return SyntaxFactory.ParseStatement($$"""
            ((global::System.Action<string,int,string[],object?[]>)global::System.AppContext.GetData("Clutch.Debug")!)({{path}},{{line}},new string[]{ {{labels}} },new object?[]{ {{values}} });
            """);
    }
}
