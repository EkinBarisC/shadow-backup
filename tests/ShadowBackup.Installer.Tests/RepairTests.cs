using System.ServiceProcess;

namespace ShadowBackup.Installer.Tests;

/// <summary>Repair (Settings &gt; Apps) puts a broken install right: missing program files and the service registration.</summary>
[Collection(OneProductAtATime.Name)]
public sealed class RepairTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repair_restores_a_deleted_program_file_and_a_deleted_service_registration()
    {
        var msi = InstallerUnderTest.RequireMsi();
        try
        {
            InstallerUnderTest.Install(msi).AssertSucceeded();
            Assert.True((await InstalledProduct.WaitForServiceAsync(Ct)).ExitCode == 0, "The installed service does not answer.");
            using (var service = new ServiceController(InstalledProduct.ServiceName))
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(2));
            }

            InstalledProduct.Sc("delete", InstalledProduct.ServiceName);
            File.Delete(InstalledProduct.AppExe);
            Assert.False(InstalledProduct.ServiceExists, "The service is still registered.");

            var repair = InstallerUnderTest.Repair(msi);

            repair.AssertSucceeded();
            Assert.True(File.Exists(InstalledProduct.AppExe), $"{InstalledProduct.AppExe} was not restored.");
            Assert.True(InstalledProduct.ServiceExists, "The service registration was not restored.");
            using (var service = new ServiceController(InstalledProduct.ServiceName))
            {
                service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMinutes(1));
                Assert.Equal(ServiceStartMode.Automatic, service.StartType);
            }

            Assert.NotNull(InstalledProduct.FailureActions());
            var status = await InstalledProduct.WaitForServiceAsync(Ct);
            Assert.True(status.ExitCode == 0, status.ToString());
        }
        finally
        {
            InstallerUnderTest.UninstallAny(msi);
        }
    }
}
