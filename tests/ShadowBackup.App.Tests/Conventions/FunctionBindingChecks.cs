using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ShadowBackup.App.Tests.Conventions;

/// <summary>
/// Checks the <c>{x:Bind local:Page.Function(args)}</c> bindings of the app's XAML. The code <c>x:Bind</c> generates
/// does not call a function again when an argument becomes <see langword="null"/>: the target keeps the value of the
/// last call (a closed panel stays on screen). So every argument must be unable to be <see langword="null"/>:
/// <list type="bullet">
/// <item>each parameter of the function is a non-nullable value type (<c>bool</c>, <c>int</c>, an enum...), never a
/// string, an object or a <c>T?</c>;</item>
/// <item>an argument whose path goes through an object that can be swapped or <see langword="null"/>
/// (<c>ViewModel.Editor.IsSaving</c>; any step between the root and the last property, the page's <c>ViewModel</c>
/// excepted) needs a <c>FallbackValue</c>, which the generated code does set when that step is
/// <see langword="null"/>;</item>
/// <item>the function is a static method of an app type (<c>local:</c>), found in its code-behind.</item>
/// </list>
/// </summary>
internal static partial class FunctionBindingChecks
{
    /// <summary>The value types a parameter may be declared with by keyword.</summary>
    private static readonly HashSet<SyntaxKind> ValueTypeKeywords =
    [
        SyntaxKind.BoolKeyword, SyntaxKind.ByteKeyword, SyntaxKind.SByteKeyword, SyntaxKind.ShortKeyword, SyntaxKind.UShortKeyword,
        SyntaxKind.IntKeyword, SyntaxKind.UIntKeyword, SyntaxKind.LongKeyword, SyntaxKind.ULongKeyword, SyntaxKind.FloatKeyword,
        SyntaxKind.DoubleKeyword, SyntaxKind.DecimalKeyword, SyntaxKind.CharKeyword,
    ];

    /// <summary>
    /// The function bindings in <paramref name="xaml"/> that can miss a <see langword="null"/>, as
    /// "line: element.Property: reason".
    /// </summary>
    /// <param name="codeBehindOf">The C# source of an app type's code-behind, by class name; <see langword="null"/> when there is none.</param>
    /// <param name="resolveType">A type by its simple name (the ViewModels', the contracts' and the runtime's); <see langword="null"/> when unknown.</param>
    public static IEnumerable<string> NullableArguments(string xaml, Func<string, string?> codeBehindOf, Func<string, Type?> resolveType)
    {
        foreach (var element in XDocument.Parse(xaml, LoadOptions.SetLineInfo).Descendants())
        {
            foreach (var attribute in element.Attributes())
            {
                var value = attribute.Value.Trim();
                if (!value.StartsWith("{x:Bind", StringComparison.Ordinal) || !value.Contains('(', StringComparison.Ordinal))
                {
                    continue;
                }

                var where = $"line {((IXmlLineInfo)element).LineNumber}: <{element.Name.LocalName}>.{attribute.Name.LocalName}";
                var call = FunctionCall().Match(value);
                if (!call.Success)
                {
                    yield return $"{where}: a function binding that is not a static local: function";
                    continue;
                }

                var (type, method, rest) = (call.Groups["type"].Value, call.Groups["method"].Value, call.Groups["rest"].Value);
                var arguments = call.Groups["args"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var hasFallback = rest.Contains("FallbackValue=", StringComparison.Ordinal);
                var inTemplate = element.Ancestors().Any(ancestor => ancestor.Name.LocalName == "DataTemplate");

                foreach (var argument in arguments.Where(argument => !hasFallback && GoesThroughAnObject(argument, inTemplate)))
                {
                    yield return $"{where}: {argument} goes through an object that can be null; give the binding a FallbackValue";
                }

                if (codeBehindOf(type) is not { } source)
                {
                    yield return $"{where}: no code-behind for {type}";
                    continue;
                }

                var parameters = Parameters(source, type, method);
                if (parameters is null)
                {
                    yield return $"{where}: no static {type}.{method}";
                    continue;
                }

                foreach (var parameter in parameters.Where(parameter => !IsNonNullableValueType(parameter.Type!, resolveType)))
                {
                    yield return $"{where}: {type}.{method}'s parameter {parameter.Identifier.ValueText} ({parameter.Type}) can be null; bind a non-null value type (a bool, an enum)";
                }
            }
        }
    }

    /// <summary>A path with a step between its root and its last property (the page's <c>ViewModel</c> is not a step).</summary>
    private static bool GoesThroughAnObject(string argument, bool inTemplate)
    {
        var steps = argument.Split('.').Length - 1;
        if (!inTemplate && argument.StartsWith("ViewModel.", StringComparison.Ordinal))
        {
            steps--;
        }

        return steps > 0;
    }

    private static List<ParameterSyntax>? Parameters(string source, string type, string method) =>
        CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Where(declaration => declaration.Identifier.ValueText == type)
            .SelectMany(declaration => declaration.Members.OfType<MethodDeclarationSyntax>())
            .FirstOrDefault(declaration => declaration.Identifier.ValueText == method && declaration.Modifiers.Any(SyntaxKind.StaticKeyword))
            ?.ParameterList.Parameters.ToList();

    private static bool IsNonNullableValueType(TypeSyntax type, Func<string, Type?> resolveType) => type switch
    {
        NullableTypeSyntax => false,
        PredefinedTypeSyntax predefined => ValueTypeKeywords.Contains(predefined.Keyword.Kind()),
        SimpleNameSyntax name => resolveType(name.Identifier.ValueText) is { IsValueType: true } resolved && Nullable.GetUnderlyingType(resolved) is null,
        QualifiedNameSyntax qualified => resolveType(qualified.Right.Identifier.ValueText) is { IsValueType: true },
        _ => false,
    };

    [GeneratedRegex(@"^\{x:Bind\s+(?:Path=)?local:(?<type>\w+)\.(?<method>\w+)\((?<args>[^()]*)\)(?<rest>[^}]*)\}$", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionCall();
}
