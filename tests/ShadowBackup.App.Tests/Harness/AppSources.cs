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

    /// <summary>
    /// The app's theme dictionaries (light, dark and high contrast): the one XAML file where colours are written out,
    /// for every other file to take through <c>{ThemeResource}</c>.
    /// </summary>
    public static string ThemeFile { get; } = Path.Combine(AppDirectory, "Themes", "Theme.xaml");

    /// <summary>The tray icon's drawing code, whose colours are the theme's (<see cref="ThemeFile"/>).</summary>
    public static string TrayIconArtFile { get; } = Path.Combine(AppDirectory, "TrayIconArt.cs");

    /// <summary>
    /// The app's icon: the <c>ApplicationIcon</c> of the app and the installer's product icon, regenerated from its SVG
    /// masters next to it by <c>scripts/New-AppIcon.ps1</c>.
    /// </summary>
    public static string AppIconFile { get; } = Path.Combine(AppDirectory, "Assets", "ShadowBackup.ico");

    /// <summary>Every XAML file of the app but <see cref="ThemeFile"/>: views, controls and shared styles.</summary>
    public static IEnumerable<string> ViewXamlFiles =>
        XamlFiles.Where(file => !string.Equals(Path.GetFullPath(file), Path.GetFullPath(ThemeFile), StringComparison.OrdinalIgnoreCase));

    /// <summary>Every C# file of the ViewModels project.</summary>
    public static IEnumerable<string> ViewModelFiles => SourceFiles(ViewModelsDirectory, "*.cs");

    /// <summary>The entries of a <c>.resw</c> file, by name.</summary>
    public static IReadOnlyDictionary<string, string> ReadResources(string path) =>
        XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(data => (string)data.Attribute("name")!, data => (string?)data.Element("value") ?? string.Empty, StringComparer.Ordinal);

    /// <summary>
    /// The C# source of the app type named <paramref name="className"/>: the code-behind of the XAML type of that name
    /// (its <c>x:Class</c>), or the views' file of that name (a static class of functions shared by every view, as
    /// <c>Views/BindFunctions.cs</c>); <see langword="null"/> when there is none.
    /// </summary>
    public static string? CodeBehindOf(string className) =>
        XamlFiles
            .Where(file => File.Exists(file + ".cs"))
            .Where(file => ((string?)XDocument.Load(file).Root!.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml")))?.Split('.')[^1] == className)
            .Select(file => File.ReadAllText(file + ".cs"))
            .FirstOrDefault()
        ?? (File.Exists(Path.Combine(AppDirectory, "Views", className + ".cs")) ? File.ReadAllText(Path.Combine(AppDirectory, "Views", className + ".cs")) : null);

    /// <summary>
    /// A type the app's code-behind can name by its simple name: the ViewModels', the service contracts' or the
    /// runtime's (<c>DateTimeOffset</c>, <c>TimeSpan</c>); <see langword="null"/> for any other (WinUI's).
    /// </summary>
    public static Type? ResolveType(string simpleName) =>
        new[] { typeof(ViewModels.PlansViewModel).Assembly, typeof(Contracts.RunKind).Assembly, typeof(object).Assembly }
            .SelectMany(assembly => assembly.GetExportedTypes())
            .FirstOrDefault(type => type.Name == simpleName && type.Namespace is "System" or "ShadowBackup.App.ViewModels" or "ShadowBackup.Contracts");

    private static IEnumerable<string> SourceFiles(string directory, string pattern) =>
        Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(Path.GetRelativePath(directory, path)));

    private static bool IsBuildOutput(string relativePath) =>
        relativePath.Split(Path.DirectorySeparatorChar)[0] is "bin" or "obj";

    private static string Metadata(string key) =>
        typeof(AppSources).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == key).Value!;
}
