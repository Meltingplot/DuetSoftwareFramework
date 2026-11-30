using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace UnitTests.Codes;

/// <summary>
/// Place in the DSF source that waits with a cancellation token or touches a token or a token source (design/job-path-regression-plan.md, U6)
/// </summary>
/// <param name="File">Path relative to src/DuetControlServer, with forward slashes</param>
/// <param name="Member">Type and member, e.g. "MCodeHandler.CodeExecutedAsync"; constructors are ".ctor"</param>
/// <param name="Kind">"await" (an await of a call with a CancellationToken parameter, passed or left at its default), "token" (a statement that reads,
/// assigns, cancels, disposes or creates a token or token source, or calls a method named after one), "param", "field" or "property"</param>
/// <param name="Scope">Enclosing switch sections, lambdas and local functions within the member, or empty</param>
/// <param name="Text">Normalised source text: the await expression, the statement (only the header of a compound statement), the parameter or the declaration</param>
/// <param name="Ordinal">1 for the first site with the same file, member, kind, scope and text, 2 for the second and so on</param>
/// <param name="Line">Line of the site, for the reader only. It is not part of <see cref="Key"/>, so that unrelated edits do not change the key</param>
public sealed record TokenSite(string File, string Member, string Kind, string Scope, string Text, int Ordinal, int Line)
{
    /// <summary>
    /// Identity of the site, stable against edits elsewhere in the file
    /// </summary>
    public string Key => $"{File} | {Member} | {Kind} | {Scope} | {Text}" + ((Ordinal > 1) ? $" #{Ordinal}" : string.Empty);
}

/// <summary>
/// Finds the <see cref="TokenSite"/>s of C# source with the semantic model of Roslyn, so that a token passed by default is found as well
/// </summary>
public static class TokenSiteScanner
{
    /// <summary>
    /// Source file to scan
    /// </summary>
    /// <param name="Path">Path as reported in <see cref="TokenSite.File"/></param>
    /// <param name="Text">Content</param>
    /// <param name="RootMethods">Null to scan every member, else the names of the methods to scan together with the methods of the same file they call</param>
    public sealed record SourceFile(string Path, string Text, IReadOnlyCollection<string>? RootMethods);

    /// <summary>
    /// Compiler errors inside the scanned members of the last scan. A member that does not bind may hide a site, so callers check this is empty
    /// </summary>
    public sealed class ScanResult
    {
        /// <summary>
        /// Sites in source order per file
        /// </summary>
        public List<TokenSite> Sites { get; } = [];

        /// <summary>
        /// Errors of the compiler inside the scanned members
        /// </summary>
        public List<string> BindingErrors { get; } = [];
    }

    /// <summary>
    /// Metadata references of the running test: the runtime and every assembly next to the test assembly, so that DuetControlServer binds.
    /// The scan compiles as "UnitTests", which sees the internals of DuetControlServer (InternalsVisibleTo), so the real UnitTests.dll is left out
    /// </summary>
    /// <param name="testDirectory">Directory of the test assembly</param>
    /// <returns>Metadata references</returns>
    public static List<MetadataReference> GetReferences(string testDirectory)
    {
        List<string> candidates = [.. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)];
        candidates.AddRange(Directory.GetFiles(testDirectory, "*.dll"));

        Dictionary<string, MetadataReference> references = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in candidates)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (name == CompilationName || references.ContainsKey(name))
            {
                continue;
            }

            try
            {
                AssemblyName.GetAssemblyName(path);
            }
            catch (BadImageFormatException)
            {
                // Native library
                continue;
            }
            references.Add(name, MetadataReference.CreateFromFile(path));
        }
        return [.. references.Values];
    }

    /// <summary>
    /// Name of the compilation of the scanned files
    /// </summary>
    private const string CompilationName = "UnitTests";

    /// <summary>
    /// Scan the given files
    /// </summary>
    /// <param name="files">Files to scan</param>
    /// <param name="references">Metadata references</param>
    /// <returns>Sites and binding errors</returns>
    public static ScanResult Scan(IReadOnlyList<SourceFile> files, IEnumerable<MetadataReference> references)
    {
        CSharpParseOptions parseOptions = new(LanguageVersion.Preview);
        List<SyntaxTree> trees = [.. files.Select(file => CSharpSyntaxTree.ParseText(file.Text, parseOptions, file.Path))];
        CSharpCompilation compilation = CSharpCompilation.Create(CompilationName, trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        ScanResult result = new();
        for (int i = 0; i < files.Count; i++)
        {
            SyntaxTree tree = trees[i];
            SemanticModel model = compilation.GetSemanticModel(tree);
            List<MemberDeclarationSyntax> members = SelectMembers(tree, model, files[i].RootMethods);

            List<TokenSite> fileSites = [];
            foreach (MemberDeclarationSyntax member in members)
            {
                foreach (Diagnostic diagnostic in model.GetDiagnostics(member.Span).Where(d => d.Severity == DiagnosticSeverity.Error))
                {
                    result.BindingErrors.Add($"{files[i].Path}:{diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1}: {diagnostic.GetMessage()}");
                }
                fileSites.AddRange(ScanMember(files[i].Path, member, model));
            }

            // Number sites with the same identity in source order
            Dictionary<string, int> counts = [];
            foreach (TokenSite site in fileSites.OrderBy(site => site.Line))
            {
                string identity = $"{site.Member} | {site.Kind} | {site.Scope} | {site.Text}";
                counts[identity] = counts.TryGetValue(identity, out int count) ? count + 1 : 1;
                result.Sites.Add(site with { Ordinal = counts[identity] });
            }
        }
        return result;
    }

    /// <summary>
    /// Select the members to scan
    /// </summary>
    private static List<MemberDeclarationSyntax> SelectMembers(SyntaxTree tree, SemanticModel model, IReadOnlyCollection<string>? rootMethods)
    {
        SyntaxNode root = tree.GetRoot();
        List<MemberDeclarationSyntax> allMembers = [.. root.DescendantNodes().OfType<MemberDeclarationSyntax>().Where(member => member is not BaseTypeDeclarationSyntax and not BaseNamespaceDeclarationSyntax)];
        if (rootMethods is null)
        {
            return allMembers;
        }

        // Start with the named methods that have a body and add the methods of this file they call, transitively
        List<MemberDeclarationSyntax> selected = [];
        Queue<MemberDeclarationSyntax> pending = new(allMembers.OfType<MethodDeclarationSyntax>().Where(method => rootMethods.Contains(method.Identifier.Text) && (method.Body is not null || method.ExpressionBody is not null)));
        while (pending.TryDequeue(out MemberDeclarationSyntax? member))
        {
            if (selected.Contains(member))
            {
                continue;
            }
            selected.Add(member);

            foreach (InvocationExpressionSyntax invocation in member.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                ISymbol? symbol = GetSymbol(model, invocation);
                foreach (SyntaxReference reference in symbol?.DeclaringSyntaxReferences ?? [])
                {
                    if (reference.SyntaxTree == tree && reference.GetSyntax() is MemberDeclarationSyntax callee && allMembers.Contains(callee))
                    {
                        pending.Enqueue(callee);
                    }
                }
            }
        }
        return [.. selected.OrderBy(member => member.SpanStart)];
    }

    /// <summary>
    /// Find the sites of a member
    /// </summary>
    private static IEnumerable<TokenSite> ScanMember(string file, MemberDeclarationSyntax member, SemanticModel model)
    {
        List<TokenSite> sites = [];
        string memberName = GetMemberName(member);

        // Declarations of fields and properties
        switch (member)
        {
            case BaseFieldDeclarationSyntax field when IsTokenType(model.GetTypeInfo(field.Declaration.Type).Type):
                sites.Add(NewSite(file, memberName, "field", string.Empty, Normalize(field.WithAttributeLists(default)), field));
                return sites;

            case BasePropertyDeclarationSyntax property when IsTokenType(model.GetTypeInfo(property.Type).Type):
                sites.Add(NewSite(file, memberName, "property", string.Empty, Normalize(property.WithAttributeLists(default)), property));
                return sites;
        }

        // Parameters of the member and its local functions and lambdas
        foreach (ParameterSyntax parameter in member.DescendantNodes().OfType<ParameterSyntax>())
        {
            if (parameter.Type is not null && IsTokenType(model.GetTypeInfo(parameter.Type).Type))
            {
                sites.Add(NewSite(file, memberName, "param", GetScope(parameter, member), Normalize(parameter.WithAttributeLists(default)), parameter));
            }
        }

        // Awaits of calls that take a token
        List<TextSpan> awaitSpans = [];
        foreach (SyntaxNode node in member.DescendantNodes())
        {
            ExpressionSyntax? awaited = node switch
            {
                AwaitExpressionSyntax awaitExpression => awaitExpression.Expression,
                ForEachStatementSyntax forEach when forEach.AwaitKeyword != default => forEach.Expression,
                _ => null
            };
            if (awaited is not null && TakesToken(awaited, model))
            {
                string text = (node is ForEachStatementSyntax forEachStatement) ? Normalize(forEachStatement.WithStatement(SyntaxFactory.Block())) : Normalize(node);
                sites.Add(NewSite(file, memberName, "await", GetScope(node, member), text, node));
                awaitSpans.Add(awaited.Span);
            }
        }

        // Statements that touch a token or a token source outside those awaits
        HashSet<SyntaxNode> anchors = [];
        foreach (SyntaxNode node in member.DescendantNodes())
        {
            if (awaitSpans.Any(span => span.Contains(node.Span)) || node.Ancestors().Any(ancestor => ancestor is ParameterSyntax or AttributeSyntax))
            {
                continue;
            }

            bool touchesToken = node switch
            {
                VariableDeclarationSyntax declaration => IsTokenType(model.GetTypeInfo(declaration.Type).Type),
                ExpressionSyntax expression => TouchesToken(expression, model),
                _ => false
            };
            if (touchesToken && GetAnchor(node, member) is SyntaxNode anchor)
            {
                anchors.Add(anchor);
            }
        }

        foreach (SyntaxNode anchor in anchors)
        {
            sites.Add(NewSite(file, memberName, "token", GetScope(anchor, member), Normalize(GetHeader(anchor)), anchor));
        }
        return sites;
    }

    /// <summary>
    /// Check whether an expression is a token or a token source, or calls a method named after one such as Code.ResetCancellationToken
    /// </summary>
    private static bool TouchesToken(ExpressionSyntax expression, SemanticModel model)
    {
        if (SyntaxFacts.IsInTypeOnlyContext(expression) || model.GetSymbolInfo(expression).Symbol is ITypeSymbol or INamespaceSymbol)
        {
            return false;
        }
        if (expression is InvocationExpressionSyntax invocation && GetSymbol(model, invocation)?.Name is string name &&
            (name.Contains("CancellationToken", StringComparison.Ordinal) || name.Contains("TokenSource", StringComparison.Ordinal)))
        {
            return true;
        }

        Microsoft.CodeAnalysis.TypeInfo typeInfo = model.GetTypeInfo(expression);
        return IsTokenType(typeInfo.Type) || (expression.IsKind(SyntaxKind.DefaultLiteralExpression) && IsTokenType(typeInfo.ConvertedType));
    }

    /// <summary>
    /// Check whether an awaited expression calls a method that takes a token or passes one
    /// </summary>
    private static bool TakesToken(ExpressionSyntax awaited, SemanticModel model)
    {
        foreach (SyntaxNode node in awaited.DescendantNodesAndSelf(descendIntoChildren: child => child is not AnonymousFunctionExpressionSyntax))
        {
            if (node is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
            {
                if (GetSymbol(model, node) is IMethodSymbol method && method.Parameters.Any(parameter => IsTokenType(parameter.Type)))
                {
                    return true;
                }
            }
            else if (node is ArgumentSyntax argument && IsTokenType(model.GetTypeInfo(argument.Expression).Type))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Get the symbol of a node, falling back to the only candidate if binding failed
    /// </summary>
    private static ISymbol? GetSymbol(SemanticModel model, SyntaxNode node)
    {
        SymbolInfo info = model.GetSymbolInfo(node);
        return info.Symbol ?? ((info.CandidateSymbols.Length == 1) ? info.CandidateSymbols[0] : null);
    }

    /// <summary>
    /// Check whether a type is CancellationToken or CancellationTokenSource, also as array element
    /// </summary>
    private static bool IsTokenType(ITypeSymbol? type)
    {
        if (type is IArrayTypeSymbol array)
        {
            type = array.ElementType;
        }
        if (type is INamedTypeSymbol { IsGenericType: true } generic && generic.ConstructedFrom.SpecialType == SpecialType.System_Nullable_T)
        {
            type = generic.TypeArguments[0];
        }
        return type is not null && type.ContainingNamespace?.ToDisplayString() == "System.Threading" && type.Name is "CancellationToken" or "CancellationTokenSource";
    }

    /// <summary>
    /// Get the statement, catch clause or expression body a node belongs to
    /// </summary>
    private static SyntaxNode? GetAnchor(SyntaxNode node, MemberDeclarationSyntax member)
    {
        for (SyntaxNode? current = node; current is not null && current != member; current = current.Parent)
        {
            if (current is StatementSyntax and not BlockSyntax)
            {
                // A node in the body of a compound statement belongs to the inner statement, which the loop has returned already
                return current;
            }
            if (current is CatchClauseSyntax or CatchFilterClauseSyntax)
            {
                return (current is CatchFilterClauseSyntax filter) ? filter.Parent : current;
            }
            if (current is ArrowExpressionClauseSyntax or EqualsValueClauseSyntax or ConstructorInitializerSyntax)
            {
                if (current.Parent == member || current.Parent is AccessorDeclarationSyntax || current.Parent?.Parent?.Parent == member)
                {
                    return current;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Reduce a compound statement or catch clause to its header, so that the site does not change with its body
    /// </summary>
    private static SyntaxNode GetHeader(SyntaxNode anchor) => anchor switch
    {
        IfStatementSyntax ifStatement => ifStatement.WithStatement(SyntaxFactory.Block()).WithElse(null),
        WhileStatementSyntax whileStatement => whileStatement.WithStatement(SyntaxFactory.Block()),
        DoStatementSyntax doStatement => doStatement.WithStatement(SyntaxFactory.Block()),
        ForStatementSyntax forStatement => forStatement.WithStatement(SyntaxFactory.Block()),
        CommonForEachStatementSyntax forEach => forEach.WithStatement(SyntaxFactory.Block()),
        UsingStatementSyntax usingStatement => usingStatement.WithStatement(SyntaxFactory.Block()),
        LockStatementSyntax lockStatement => lockStatement.WithStatement(SyntaxFactory.Block()),
        SwitchStatementSyntax switchStatement => switchStatement.WithSections(default),
        CatchClauseSyntax catchClause => catchClause.WithBlock(SyntaxFactory.Block()),
        _ => anchor
    };

    /// <summary>
    /// Describe where in the member a node is: switch sections, lambdas and local functions from the outside in
    /// </summary>
    private static string GetScope(SyntaxNode node, MemberDeclarationSyntax member)
    {
        List<string> parts = [];
        foreach (SyntaxNode ancestor in node.Ancestors().TakeWhile(ancestor => ancestor != member))
        {
            switch (ancestor)
            {
                case SwitchSectionSyntax section:
                    parts.Add(string.Join(", ", section.Labels.Select(label => Normalize(label).TrimEnd(':').Trim())));
                    break;
                case LocalFunctionStatementSyntax localFunction:
                    parts.Add("local " + localFunction.Identifier.Text);
                    break;
                case AnonymousFunctionExpressionSyntax:
                    parts.Add("lambda");
                    break;
            }
        }
        parts.Reverse();
        return string.Join(" / ", parts);
    }

    /// <summary>
    /// Name of a member with its containing types
    /// </summary>
    private static string GetMemberName(MemberDeclarationSyntax member)
    {
        string name = member switch
        {
            MethodDeclarationSyntax method => method.Identifier.Text,
            ConstructorDeclarationSyntax => ".ctor",
            DestructorDeclarationSyntax => ".dtor",
            PropertyDeclarationSyntax property => property.Identifier.Text,
            IndexerDeclarationSyntax => "this[]",
            EventDeclarationSyntax eventDeclaration => eventDeclaration.Identifier.Text,
            BaseFieldDeclarationSyntax field => string.Join(", ", field.Declaration.Variables.Select(variable => variable.Identifier.Text)),
            OperatorDeclarationSyntax operatorDeclaration => "operator " + operatorDeclaration.OperatorToken.Text,
            ConversionOperatorDeclarationSyntax conversion => "operator " + Normalize(conversion.Type),
            _ => member.Kind().ToString()
        };

        foreach (BaseTypeDeclarationSyntax type in member.Ancestors().OfType<BaseTypeDeclarationSyntax>())
        {
            name = type.Identifier.Text + "." + name;
        }
        return name;
    }

    /// <summary>
    /// Create a site, numbered later
    /// </summary>
    private static TokenSite NewSite(string file, string member, string kind, string scope, string text, SyntaxNode node) =>
        new(file, member, kind, scope, text, 0, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1);

    /// <summary>
    /// Source text of a node without comments and with canonical whitespace on one line
    /// </summary>
    public static string Normalize(SyntaxNode node)
    {
        SyntaxNode stripped = new CommentStripper().Visit(node);
        string text = stripped.NormalizeWhitespace(indentation: string.Empty, eol: " ").ToFullString();
        return WhiteSpace.Replace(text, " ").Trim();
    }

    /// <summary>
    /// Runs of white space
    /// </summary>
    private static readonly Regex WhiteSpace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// Removes comments and preprocessor directives
    /// </summary>
    private sealed class CommentStripper() : CSharpSyntaxRewriter(visitIntoStructuredTrivia: false)
    {
        public override SyntaxTrivia VisitTrivia(SyntaxTrivia trivia) =>
            trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
            trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia) ||
            trivia.IsDirective ? default : trivia;
    }
}
