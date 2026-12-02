using System.Text;

namespace ShadowBackup.Cli;

/// <summary>Asks the user for a secret without echoing it.</summary>
internal interface IPasswordPrompt
{
    /// <summary>Returns the typed secret, or <see langword="null"/> when there is no interactive console to ask.</summary>
    string? ReadPassword(string prompt);
}

/// <summary>Reads a password from the console key by key, echoing nothing.</summary>
internal sealed class ConsolePasswordPrompt : IPasswordPrompt
{
    public string? ReadPassword(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }

        Console.Error.Write(prompt);
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0)
                {
                    password.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                password.Append(key.KeyChar);
            }
        }

        Console.Error.WriteLine();
        return password.ToString();
    }
}
