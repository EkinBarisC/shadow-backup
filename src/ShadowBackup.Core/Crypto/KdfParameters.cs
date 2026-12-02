namespace ShadowBackup.Crypto;

/// <summary>Argon2id parameters stored in a key file (docs/format.md §4.2).</summary>
/// <param name="MemoryKiB">Memory cost <c>m</c> in KiB.</param>
/// <param name="Iterations">Time cost <c>t</c> (number of passes).</param>
/// <param name="Parallelism">Lanes <c>p</c>. Only 1 is supported.</param>
internal sealed record KdfParameters(int MemoryKiB, int Iterations, int Parallelism)
{
    /// <summary>The defaults from docs/format.md, which are also the security floor for new key files.</summary>
    public static KdfParameters Default { get; } = new(MemoryKiB: 256 * 1024, Iterations: 3, Parallelism: 1);

    /// <summary>Upper bounds that keep a hostile key file from exhausting memory or time when opening.</summary>
    private const int MaxMemoryKiB = 4 * 1024 * 1024;
    private const int MaxIterations = 64;

    /// <summary>Whether these parameters can be used to open a key file.</summary>
    public bool IsUsable =>
        Parallelism == 1
        && MemoryKiB is >= 8 and <= MaxMemoryKiB
        && Iterations is >= 1 and <= MaxIterations;
}
