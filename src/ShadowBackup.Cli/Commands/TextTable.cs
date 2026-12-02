using System.Text;

namespace ShadowBackup.Cli.Commands;

/// <summary>Writes rows as space-aligned columns. The last column is never padded.</summary>
internal static class TextTable
{
    public static async Task WriteAsync(
        TextWriter output,
        IReadOnlyList<string>? header,
        IEnumerable<string[]> rows,
        IReadOnlyCollection<int>? rightAligned = null)
    {
        var all = rows.ToList();
        if (header is not null)
        {
            all.Insert(0, [.. header]);
        }

        if (all.Count == 0)
        {
            return;
        }

        var widths = new int[all[0].Length];
        foreach (var row in all)
        {
            for (var i = 0; i < row.Length; i++)
            {
                widths[i] = Math.Max(widths[i], row[i].Length);
            }
        }

        var line = new StringBuilder();
        foreach (var row in all)
        {
            line.Clear();
            for (var i = 0; i < row.Length; i++)
            {
                if (i == row.Length - 1)
                {
                    line.Append(row[i]);
                }
                else
                {
                    var right = rightAligned?.Contains(i) == true && !(header is not null && ReferenceEquals(row, all[0]));
                    line.Append(right ? row[i].PadLeft(widths[i]) : row[i].PadRight(widths[i])).Append("  ");
                }
            }

            await output.WriteLineAsync(line.ToString()).ConfigureAwait(false);
        }
    }
}
