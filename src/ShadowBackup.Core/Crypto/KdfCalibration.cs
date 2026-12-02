using System.Diagnostics;
using System.Security.Cryptography;

namespace ShadowBackup.Crypto;

/// <summary>
/// Tunes Argon2id for new key files so that unlocking takes about <see cref="Target"/> on this machine,
/// never below the <see cref="KdfParameters.Default"/> floor (docs/format.md §4.2).
/// </summary>
/// <remarks>
/// Only the time cost <c>t</c> is raised; memory stays at the floor so a key file written on a large machine still
/// opens on a small one. On a machine where the floor already takes longer than the target, the floor is used:
/// unlocking is slower there, but never weaker.
/// </remarks>
internal static class KdfCalibration
{
    /// <summary>The unlock time aimed for.</summary>
    public static readonly TimeSpan Target = TimeSpan.FromMilliseconds(500);

    /// <summary>Caps the time cost so a key file written on a fast machine opens in reasonable time on a slower one.</summary>
    public const int MaxIterations = 12;

    private static readonly Lazy<KdfParameters> Measured = new(() => Calibrate(MeasureOnce));

    /// <summary>Parameters calibrated on this machine, measured once per process.</summary>
    public static KdfParameters ForThisMachine => Measured.Value;

    /// <summary>Calibrates from <paramref name="measure"/>, which times one derivation with the given parameters.</summary>
    public static KdfParameters Calibrate(Func<KdfParameters, TimeSpan> measure)
    {
        var floor = KdfParameters.Default;
        var elapsed = measure(floor);
        if (elapsed >= Target)
        {
            return floor;
        }

        // Argon2id's running time grows linearly with t; round down so the target is not overshot.
        var iterations = elapsed <= TimeSpan.Zero
            ? MaxIterations
            : (int)Math.Min(MaxIterations, Math.Floor(floor.Iterations * (Target / elapsed)));
        return floor with { Iterations = Math.Max(floor.Iterations, iterations) };
    }

    private static TimeSpan MeasureOnce(KdfParameters parameters)
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var salt = RandomNumberGenerator.GetBytes(Argon2id.SaltSize);
        var stopwatch = Stopwatch.StartNew();
        CryptographicOperations.ZeroMemory(Argon2id.DeriveKek(secret, salt, parameters));
        return stopwatch.Elapsed;
    }
}
