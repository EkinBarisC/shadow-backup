using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ShadowBackup.Cli.Commands;

/// <summary>Builds the <c>--json</c> output of list commands: indented, with non-ASCII text (paths) left readable.</summary>
internal static class CliJson
{
    private static readonly JsonWriterOptions Options = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Write(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, Options))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
