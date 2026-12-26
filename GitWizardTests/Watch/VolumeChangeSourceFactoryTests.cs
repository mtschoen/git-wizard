using System.Runtime.Versioning;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using MFTLib;

namespace GitWizardTests.Watch;

[TestFixture]
[NonParallelizable]
public class VolumeChangeSourceFactoryTests
{
    [TearDown]
    public void TearDown()
    {
        VolumeChangeSourceFactory.ResetToDefaults();
    }

    [Test]
    [Category("OsSpecific")]
    public void IsElevated_OnLinux_MatchesProcessPrivilege()
    {
        if (OperatingSystem.IsLinux())
        {
            var isElevated = VolumeChangeSourceFactory.IsElevated();
            var expected = LinuxNative.GetEffectiveUserId() == 0;
            Assert.That(isElevated, Is.EqualTo(expected));
        }
        else
        {
            Assert.Ignore("Linux-only test.");
        }
    }

    [Test]
    public void IsElevated_Override_ReturnsConfiguredValue()
    {
        VolumeChangeSourceFactory._isElevatedOverride = () => true;
        Assert.That(VolumeChangeSourceFactory.IsElevated(), Is.True);

        VolumeChangeSourceFactory._isElevatedOverride = () => false;
        Assert.That(VolumeChangeSourceFactory.IsElevated(), Is.False);
    }

    [Test]
    public void IsElevated_SimulatedUnsupportedPlatform_ReturnsFalse()
    {
        VolumeChangeSourceFactory._isWindowsOverride = () => false;
        VolumeChangeSourceFactory._isLinuxOverride = () => false;

        Assert.That(VolumeChangeSourceFactory.IsElevated(), Is.False);
    }

    [Test]
    public void IsElevated_SimulatedWindows_CallsElevationUtilities()
    {
        VolumeChangeSourceFactory._isWindowsOverride = () => true;
        VolumeChangeSourceFactory._isLinuxOverride = () => false;

        // ElevationUtilities on non-Windows returns false without error
        Assert.That(VolumeChangeSourceFactory.IsElevated(), Is.EqualTo(ElevationUtilities.DefaultProvider.IsElevated()));
    }

    [Test]
    [Category("OsSpecific")]
    public async Task Create_Default_ReturnsPlatformSpecificSource()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Assert.Throws<PlatformNotSupportedException>(() => VolumeChangeSourceFactory.Create());
            return;
        }

        await using var source = VolumeChangeSourceFactory.Create();

        if (OperatingSystem.IsWindows())
        {
            Assert.That(source.GetType().Name, Is.EqualTo("IndexVolumeChangeSource"));
        }
        else
        {
            Assert.That(source.GetType().Name, Is.EqualTo("FanotifyVolumeChangeSource"));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    [Platform("Linux")]
    [Category("OsSpecific")]
    public async Task LibraryDefaultDependencies_CreateTheInProcessSource_RegardlessOfElevation(bool isRoot)
    {
        VolumeChangeSourceFactory._isElevatedOverride = () => isRoot;

        // Only GitWizardUI dispatches the helper flag, so the library must never select pkexec itself.
        await using var source = RepositoryDiscoveryDependencies.CreateDefault().CreateLinuxSource();

        Assert.That(source.GetType().Name, Is.EqualTo("FanotifyVolumeChangeSource"));
    }

    [Test]
    [Platform("Linux")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("linux")]
    public void ProbeLinuxCapability_MatchesFanotifyInteropProbe_AndValidatesPath()
    {
        var missingPath = Path.Combine(TempDirectory.SystemTempPath, $"missing-{Guid.NewGuid():N}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                VolumeChangeSourceFactory.ProbeLinuxCapability(TempDirectory.SystemTempPath),
                Is.EqualTo(FanotifyInterop.Probe(TempDirectory.SystemTempPath)));
            Assert.That(
                () => VolumeChangeSourceFactory.ProbeLinuxCapability(" "),
                Throws.ArgumentException);
            Assert.That(
                () => VolumeChangeSourceFactory.ProbeLinuxCapability(missingPath),
                Throws.ArgumentException);
        }
    }

    [Test]
    public async Task Create_WithOverride_ReturnsConfiguredSource()
    {
        var fakeSource = new ScriptedVolumeChangeSource([]);
        VolumeChangeSourceFactory._sourceFactoryOverride = () => fakeSource;

        await using var source = VolumeChangeSourceFactory.Create();
        Assert.That(source, Is.SameAs(fakeSource));
    }

    [Test]
    public void Create_SimulatedUnsupportedPlatform_ThrowsPlatformNotSupportedException()
    {
        VolumeChangeSourceFactory._isWindowsOverride = () => false;
        VolumeChangeSourceFactory._isLinuxOverride = () => false;

        Assert.Throws<PlatformNotSupportedException>(() => VolumeChangeSourceFactory.Create());
    }

    [Test]
    public async Task Create_WindowsWithPreparedIndex_CreatesIndexVolumeChangeSource()
    {
        VolumeChangeSourceFactory._isWindowsOverride = () => true;
        VolumeChangeSourceFactory._isLinuxOverride = () => false;
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        var source = VolumeChangeSourceFactory.Create(fixture.Owner,
            _ => throw new AssertionException("Construction must not connect"));
        try
        {
            Assert.That(source.GetType().Name, Is.EqualTo("IndexVolumeChangeSource"));
            await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
            Assert.That(fixture.Owner.IsDisposed, Is.False);
        }
        finally
        {
            await source.DisposeAsync();
        }
        Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task Create_OnWindows_OpensTheIndexThroughTheBrokerLauncherOnlyForRequestedDrives()
    {
        var launches = 0;
        await using var source = VolumeChangeSourceFactory.Create(null, _ =>
        {
            launches++;
            return true;
        });

        var result = await source.ArmAndCatchUpAsync([], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(launches, Is.Zero);
        }
    }
}
