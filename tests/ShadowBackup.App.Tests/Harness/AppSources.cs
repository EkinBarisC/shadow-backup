using System.Reflection;
using System.Xml.Linq;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>Where the app's sources are: its XAML and <c>.resw</c> files, and the ViewModels' C# files.</summary>
internal static class AppSources
{
    /// <summary><c>src/ShadowBackup.App</c>.</summary>
    public static string AppDirectory { get; } = Metadata("AppSourceDirectory");

    /// <summary><c>src/ShadowBackup.App.ViewModels</c>.</summary>
    public static string ViewModelsDirectory { get; } = Metadata("ViewModelsSourceDirectory");

    /// <summary>The English resources: the language every other one is checked against.</summary>
    public static string EnglishResources { get; } = Path.Combine(AppDirectory, "Strings", "en-US", "Resources.resw");

    /// <summary>The Turkish resources: every English resource, translated.</summary>
    public static string TurkishResources { get; } = Path.Combine(AppDirectory, "Strings", "tr-TR", "Resources.resw");

    /// <summary>Every XAML file of the app.</summary>
    public static IEnumerable<string> XamlFiles => SourceFiles(AppDirectory, "*.xaml");

    /// <summary>Every C# file of the ViewModels project.</summary>
    public static IEnumerable<string> ViewModelFiles => SourceFiles(ViewModelsDirectory, "*.cs");

    /// <summary>The entries of a <c>.resw</c> file, by name.</summary>
    public static IReadOnlyDictionary<string, string> ReadResources(string path) =>
        XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(data => (string)data.Attribute("name")!, data => (string?)data.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static IEnumerable<string> SourceFiles(string directory, string pattern) =>
        Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(Path.GetRelativePath(directory, path)));

    private static bool IsBuildOutput(string relativePath) =>
        relativePath.Split(Path.DirectorySeparatorChar)[0] is "bin" or "obj";

    private static string Metadata(string key) =>
        typeof(AppSources).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == key).Value!;
}
