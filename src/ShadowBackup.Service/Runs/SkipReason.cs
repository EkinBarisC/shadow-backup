namespace ShadowBackup.Service.Runs;

/// <summary>
/// Why a condition held a scheduled run back: the English <paramref name="Text"/> recorded as the Skipped run's error, its
/// stable <paramref name="Code"/> (Contracts.ServiceMessageCodes) and the values the text names.
/// </summary>
internal sealed record SkipReason(string Text, string Code, params IReadOnlyList<string> Args);
