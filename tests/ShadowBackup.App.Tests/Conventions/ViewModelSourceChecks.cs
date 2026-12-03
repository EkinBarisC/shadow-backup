using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// Checks over the ViewModels' C# sources. User-visible text comes from resources through <c>IStrings.Text</c> and
/// <c>IStrings.Format</c>, whose first argument is a resource key. Any other string literal that reads like words
/// (letters and a space) is taken as user-visible; literals in attributes (log messages) are not.
/// </summary>
internal static class ViewModelSourceChecks
{
    /// <summary>The <c>IStrings</c> members whose first argument is a resource key.</summary>
    private static readonly HashSet<string> ResourceMethods = new(StringComparer.Ordinal) { "Text", "Format" };

    /// <summary>User-visible literals in <paramref name="source"/>, as "line: text".</summary>
    public static IEnumerable<string> UserVisibleLiterals(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var node in root.DescendantNodes())
        {
            var text = node switch
            {
                LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
                InterpolatedStringTextSyntax interpolated => interpolated.TextToken.ValueText,
                _ => null,
            };
            if (text is not null && ReadsLikeWords(text) && !IsInAttribute(node) && ResourceKeyArgument(node) is null)
            {
                yield return $"line {node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: \"{text}\"";
            }
        }
    }

    /// <summary>The constant resource keys <paramref name="source"/> passes to <c>IStrings</c>.</summary>
    public static IEnumerable<string> ResourceKeys(string source) =>
        CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
            .OfType<LiteralExpressionSyntax>()
            .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression) && ResourceKeyArgument(literal) is not null)
            .Select(literal => literal.Token.ValueText);

    private static bool ReadsLikeWords(string text) => text.Any(char.IsLetter) && text.Any(char.IsWhiteSpace);

    private static bool IsInAttribute(SyntaxNode node) => node.Ancestors().OfType<AttributeSyntax>().Any();

    /// <summary>The <c>IStrings</c> call <paramref name="node"/> is the key of, if any.</summary>
    private static InvocationExpressionSyntax? ResourceKeyArgument(SyntaxNode node)
    {
        var argument = node.Ancestors().OfType<ArgumentSyntax>().FirstOrDefault();
        if (argument?.Parent is not ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } list || list.Arguments[0] != argument)
        {
            return null;
        }

        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            _ => null,
        };
        return name is not null && ResourceMethods.Contains(name) ? invocation : null;
    }
}
