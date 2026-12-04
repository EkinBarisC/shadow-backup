namespace ShadowBackup.Service.Runs;

/// <summary>
/// A message the service records in English <paramref name="Text"/>, with its stable <paramref name="Code"/>
/// (Contracts.ServiceMessageCodes) and the values the text names, so a client shows it in its user's language: why a
/// condition held a scheduled run back (the Skipped run's error), or more about what started a run (its trigger details).
/// </summary>
internal sealed record CodedMessage(string Text, string Code, params IReadOnlyList<string> Args);
