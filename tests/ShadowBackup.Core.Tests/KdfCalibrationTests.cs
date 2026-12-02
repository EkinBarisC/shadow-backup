using ShadowBackup.Crypto;

namespace ShadowBackup.Tests;

/// <summary>Argon2id is tuned to the machine at key-file creation, never below the floor (docs/format.md §4.2).</summary>
public sealed class KdfCalibrationTests
{
    [Fact]
    public void A_machine_slower_than_the_target_keeps_the_floor()
    {
        var parameters = KdfCalibration.Calibrate(_ => TimeSpan.FromSeconds(2));

        Assert.Equal(KdfParameters.Default, parameters);
    }

    [Fact]
    public void A_faster_machine_raises_the_time_cost_towards_the_target()
    {
        var parameters = KdfCalibration.Calibrate(p => TimeSpan.FromMilliseconds(50 * p.Iterations));

        Assert.Equal(KdfParameters.Default with { Iterations = 10 }, parameters);
    }

    [Fact]
    public void The_time_cost_is_capped_so_slower_machines_can_still_open_the_repository()
    {
        var parameters = KdfCalibration.Calibrate(_ => TimeSpan.FromMilliseconds(1));

        Assert.Equal(KdfCalibration.MaxIterations, parameters.Iterations);
        Assert.Equal(KdfParameters.Default.MemoryKiB, parameters.MemoryKiB);
    }

    [Fact]
    public void Calibrated_parameters_are_never_below_the_floor_and_always_usable()
    {
        foreach (var ms in new[] { 0, 1, 99, 100, 160, 166, 167, 499, 500, 10_000 })
        {
            var parameters = KdfCalibration.Calibrate(_ => TimeSpan.FromMilliseconds(ms));

            Assert.InRange(parameters.Iterations, KdfParameters.Default.Iterations, KdfCalibration.MaxIterations);
            Assert.True(parameters.MemoryKiB >= KdfParameters.Default.MemoryKiB);
            Assert.True(parameters.IsUsable);
        }
    }
}
