using System.Runtime.Versioning;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace GitWizardTests.Watch.Linux;

public class FanotifyInteropTests
{
    const int InvalidArgument = 22;
    const int NoDevice = 19;
    const int NoSystemCall = 38;
    const int NotPermitted = 1;
    const int OperationNotSupported = 95;
    static readonly string ExistingDirectoryPath = TempDirectory.SystemTempPath;

    [Test]
    public void ProbeFlags_MatchLinuxUapiValues()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FanotifyConstants.ReportDirectoryFileIdAndName, Is.EqualTo(0x00000c00));
            Assert.That(FanotifyConstants.MarkFilesystem, Is.EqualTo(0x00000100));
            Assert.That(FanotifyConstants.ProbeEventMask, Is.EqualTo(0x400003c2));
            Assert.That(FanotifyConstants.CurrentWorkingDirectory, Is.EqualTo(-100));
        }
    }

    [Test]
    public void Probe_WhitespacePath_ThrowsBeforeCallingNativeApi()
    {
        var native = new FakeFanotifyNative(3);
        var probe = new FanotifyProbe(native);

        Assert.Throws<ArgumentException>(() => probe.Probe(" "));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(native.InitializeCallCount, Is.Zero);
            Assert.That(native.MarkCalls, Is.Empty);
            Assert.That(native.ClosedDescriptors, Is.Empty);
        }
    }

    [Test]
    public void Probe_FilePath_ThrowsBeforeNativeCanReportUnsupportedKernel()
    {
        var filePath = Path.GetTempFileName();
        try
        {
            var native = new FakeFanotifyNative(
                3,
                new FanotifyNativeCallResult(-1, InvalidArgument));
            var probe = new FanotifyProbe(native);

            var exception = Assert.Throws<ArgumentException>(() => probe.Probe(filePath));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exception.ParamName, Is.EqualTo("path"));
                Assert.That(native.InitializeCallCount, Is.Zero);
                Assert.That(native.MarkCalls, Is.Empty);
                Assert.That(native.ClosedDescriptors, Is.Empty);
            }
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [Test]
    public void Probe_MissingPath_ThrowsBeforeCallingNativeApi()
    {
        using var missing = new TempDirectory("gw-missing-", create: false);
        var missingPath = missing.Path;
        var native = new FakeFanotifyNative(3);
        var probe = new FanotifyProbe(native);

        var exception = Assert.Throws<ArgumentException>(() => probe.Probe(missingPath));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.ParamName, Is.EqualTo("path"));
            Assert.That(native.InitializeCallCount, Is.Zero);
            Assert.That(native.MarkCalls, Is.Empty);
            Assert.That(native.ClosedDescriptors, Is.Empty);
        }
    }

    [Test]
    public void Probe_Success_AddsAndRemovesFilesystemMarkAndClosesDescriptor()
    {
        var native = new FakeFanotifyNative(41);
        var probe = new FanotifyProbe(native);

        var result = probe.Probe(ExistingDirectoryPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(FanotifyCapabilityStatus.Available));
            Assert.That(result.IsSupported, Is.True);
            Assert.That(result.RequiresElevation, Is.False);
            Assert.That(result.ErrorNumber, Is.Zero);
            Assert.That(native.InitializeFlags, Is.EqualTo(
                FanotifyConstants.CloseOnExecute | FanotifyConstants.ReportDirectoryFileIdAndName));
            Assert.That(native.EventFileFlags, Is.EqualTo(FanotifyConstants.ReadOnly));
            Assert.That(native.MarkCalls, Has.Count.EqualTo(2));
            Assert.That(native.MarkCalls[0].Descriptor, Is.EqualTo(41));
            Assert.That(native.MarkCalls[0].Flags, Is.EqualTo(
                FanotifyConstants.MarkAdd | FanotifyConstants.MarkFilesystem));
            Assert.That(native.MarkCalls[0].Mask, Is.EqualTo(FanotifyConstants.ProbeEventMask));
            Assert.That(native.MarkCalls[0].DirectoryDescriptor, Is.EqualTo(
                FanotifyConstants.CurrentWorkingDirectory));
            Assert.That(native.MarkCalls[0].Path, Is.EqualTo(ExistingDirectoryPath));
            Assert.That(native.MarkCalls[1].Descriptor, Is.EqualTo(41));
            Assert.That(native.MarkCalls[1].Flags, Is.EqualTo(
                FanotifyConstants.MarkRemove | FanotifyConstants.MarkFilesystem));
            Assert.That(native.MarkCalls[1].Mask, Is.EqualTo(FanotifyConstants.ProbeEventMask));
            Assert.That(native.MarkCalls[1].DirectoryDescriptor, Is.EqualTo(
                FanotifyConstants.CurrentWorkingDirectory));
            Assert.That(native.MarkCalls[1].Path, Is.EqualTo(ExistingDirectoryPath));
            Assert.That(native.ClosedDescriptors, Is.EqualTo([41]));
        }
    }

    [Test]
    public void Probe_FileDescriptorZero_IsValidAndClosed()
    {
        var native = new FakeFanotifyNative(0);
        var probe = new FanotifyProbe(native);

        var result = probe.Probe(ExistingDirectoryPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(FanotifyCapabilityStatus.Available));
            Assert.That(native.MarkCalls, Has.Count.EqualTo(2));
            Assert.That(native.ClosedDescriptors, Is.EqualTo([0]));
        }
    }

    [TestCase(NotPermitted, FanotifyCapabilityStatus.RequiresElevation, true, true)]
    [TestCase(NoSystemCall, FanotifyCapabilityStatus.UnsupportedKernel, false, false)]
    [TestCase(InvalidArgument, FanotifyCapabilityStatus.UnsupportedKernel, false, false)]
    public void Probe_ExpectedInitializeError_ReturnsCapability(
        int errorNumber,
        FanotifyCapabilityStatus expectedStatus,
        bool expectedSupported,
        bool expectedRequiresElevation)
    {
        var native = new FakeFanotifyNative(new FanotifyNativeCallResult(-1, errorNumber));
        var probe = new FanotifyProbe(native);

        var result = probe.Probe(ExistingDirectoryPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(expectedStatus));
            Assert.That(result.IsSupported, Is.EqualTo(expectedSupported));
            Assert.That(result.RequiresElevation, Is.EqualTo(expectedRequiresElevation));
            Assert.That(result.ErrorNumber, Is.EqualTo(errorNumber));
            Assert.That(native.MarkCalls, Is.Empty);
            Assert.That(native.ClosedDescriptors, Is.Empty);
        }
    }

    [TestCase(NotPermitted, FanotifyCapabilityStatus.RequiresElevation, true, true)]
    [TestCase(NoSystemCall, FanotifyCapabilityStatus.UnsupportedKernel, false, false)]
    [TestCase(InvalidArgument, FanotifyCapabilityStatus.UnsupportedKernel, false, false)]
    [TestCase(NoDevice, FanotifyCapabilityStatus.UnsupportedFileSystem, false, false)]
    [TestCase(OperationNotSupported, FanotifyCapabilityStatus.UnsupportedFileSystem, false, false)]
    public void Probe_ExpectedMarkError_ReturnsCapabilityAndClosesDescriptor(
        int errorNumber,
        FanotifyCapabilityStatus expectedStatus,
        bool expectedSupported,
        bool expectedRequiresElevation)
    {
        var native = new FakeFanotifyNative(7, new FanotifyNativeCallResult(-1, errorNumber));
        var probe = new FanotifyProbe(native);

        var result = probe.Probe(ExistingDirectoryPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(expectedStatus));
            Assert.That(result.IsSupported, Is.EqualTo(expectedSupported));
            Assert.That(result.RequiresElevation, Is.EqualTo(expectedRequiresElevation));
            Assert.That(result.ErrorNumber, Is.EqualTo(errorNumber));
            Assert.That(native.MarkCalls, Has.Count.EqualTo(1));
            Assert.That(native.ClosedDescriptors, Is.EqualTo([7]));
        }
    }

    [Test]
    public void Probe_UnexpectedInitializeError_ThrowsWin32Exception()
    {
        var native = new FakeFanotifyNative(new FanotifyNativeCallResult(-1, 12));
        var probe = new FanotifyProbe(native);

        var exception = Assert.Throws<Win32Exception>(() => probe.Probe(ExistingDirectoryPath));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.NativeErrorCode, Is.EqualTo(12));
            Assert.That(native.MarkCalls, Is.Empty);
            Assert.That(native.ClosedDescriptors, Is.Empty);
        }
    }

    [Test]
    public void Probe_UnexpectedAddMarkError_ThrowsAndClosesDescriptor()
    {
        var native = new FakeFanotifyNative(9, new FanotifyNativeCallResult(-1, 28));
        var probe = new FanotifyProbe(native);

        var exception = Assert.Throws<Win32Exception>(() => probe.Probe(ExistingDirectoryPath));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.NativeErrorCode, Is.EqualTo(28));
            Assert.That(native.MarkCalls, Has.Count.EqualTo(1));
            Assert.That(native.ClosedDescriptors, Is.EqualTo([9]));
        }
    }

    [Test]
    public void Probe_UnexpectedRemoveMarkError_ThrowsAndClosesDescriptor()
    {
        var native = new FakeFanotifyNative(
            11,
            new FanotifyNativeCallResult(0, 0),
            new FanotifyNativeCallResult(-1, 5));
        var probe = new FanotifyProbe(native);

        var exception = Assert.Throws<Win32Exception>(() => probe.Probe(ExistingDirectoryPath));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.NativeErrorCode, Is.EqualTo(5));
            Assert.That(native.MarkCalls, Has.Count.EqualTo(2));
            Assert.That(native.ClosedDescriptors, Is.EqualTo([11]));
        }
    }

    [Test]
    [Platform("Linux")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("linux")]
    public void OpenDirectory_ReturnsADescriptorOpenByHandleAcceptsAsAMount()
    {
        // open_by_handle_at fails with EBADF for an O_PATH mount descriptor, so the mount descriptor must not carry it.
        const int openPathFlag = 0x200000;
        var opened = FanotifyNative.Instance.OpenDirectory(TempDirectory.SystemTempPath);
        Assert.That(opened.Value, Is.GreaterThanOrEqualTo(0), $"errno {opened.ErrorNumber}");
        try
        {
            var flagsLine = File.ReadLines($"/proc/self/fdinfo/{opened.Value}")
                .Single(line => line.StartsWith("flags:", StringComparison.Ordinal));
            var flags = Convert.ToInt32(flagsLine["flags:".Length..].Trim(), 8);

            Assert.That(flags & openPathFlag, Is.Zero);
        }
        finally
        {
            FanotifyNative.Instance.Close(opened.Value);
        }
    }

    [TestCase(128)]
    [TestCase(1500)]
    [Platform("Linux")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("linux")]
    public void ReadLink_ExistingSymbolicLink_ReturnsItsTarget(int targetLength)
    {
        using var directory = new TempDirectory();
        var linkPath = Path.Combine(directory.Path, "link");
        var target = new string('x', targetLength);
        Directory.CreateSymbolicLink(linkPath, target);

        var result = FanotifyNative.Instance.ReadLink(linkPath);

        Assert.That(result, Is.EqualTo(target));
    }

    [Test]
    [Platform("Linux")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("linux")]
    public void ReadLink_MissingPath_ReturnsNull()
    {
        using var directory = new TempDirectory(create: false);

        var result = FanotifyNative.Instance.ReadLink(directory.Path);

        Assert.That(result, Is.Null);
    }

    [Test]
    [Platform("Linux")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("linux")]
    public void TryReadFilesystemIdentifier_IdentifiesDirectoryFilesystems()
    {
        using var directory = new TempDirectory();
        var first = new FanotifyNativeCallResult(-1, 0);
        var second = new FanotifyNativeCallResult(-1, 0);
        var sharedMemory = new FanotifyNativeCallResult(-1, 0);
        try
        {
            first = FanotifyNative.Instance.OpenDirectory(directory.Path);
            second = FanotifyNative.Instance.OpenDirectory(directory.Path);
            sharedMemory = FanotifyNative.Instance.OpenDirectory("/dev/shm");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Value, Is.GreaterThanOrEqualTo(0), $"errno {first.ErrorNumber}");
                Assert.That(second.Value, Is.GreaterThanOrEqualTo(0), $"errno {second.ErrorNumber}");
                Assert.That(sharedMemory.Value, Is.GreaterThanOrEqualTo(0), $"errno {sharedMemory.ErrorNumber}");
            }

            var firstRead = FanotifyNative.Instance.TryReadFilesystemIdentifier(first.Value, out var firstIdentifier);
            var secondRead = FanotifyNative.Instance.TryReadFilesystemIdentifier(second.Value, out var secondIdentifier);
            var sharedMemoryRead = FanotifyNative.Instance.TryReadFilesystemIdentifier(
                sharedMemory.Value,
                out var sharedMemoryIdentifier);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstRead, Is.True);
                Assert.That(secondRead, Is.True);
                Assert.That(sharedMemoryRead, Is.True);
                Assert.That(secondIdentifier, Is.EqualTo(firstIdentifier));
                Assert.That(sharedMemoryIdentifier, Is.Not.EqualTo(firstIdentifier));
            }
        }
        finally
        {
            if (first.Value >= 0)
            {
                FanotifyNative.Instance.Close(first.Value);
            }

            if (second.Value >= 0)
            {
                FanotifyNative.Instance.Close(second.Value);
            }

            if (sharedMemory.Value >= 0)
            {
                FanotifyNative.Instance.Close(sharedMemory.Value);
            }
        }
    }

    [Test]
    [Platform("Linux")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("linux")]
    public void TryReadFilesystemIdentifier_InvalidDescriptor_ReturnsFalse()
    {
        var read = FanotifyNative.Instance.TryReadFilesystemIdentifier(-1, out var identifier);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(read, Is.False);
            Assert.That(identifier, Is.Zero);
        }
    }

    [Test]
    [Platform("Linux")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("linux")]
    public void NativeInterop_UnprivilegedEntries_ExerciseLinuxSyscalls()
    {
        using var directory = new TempDirectory("gw-fanotify-native-");
        var opened = FanotifyNative.Instance.OpenDirectory(directory.Path);
        Assert.That(opened.Value, Is.GreaterThanOrEqualTo(0), $"errno {opened.ErrorNumber}");
        try
        {
            var hasFilesystemId = FanotifyNative.Instance.TryReadFilesystemIdentifier(opened.Value, out _);
            var resolvedLink = FanotifyNative.Instance.ReadLink($"/proc/self/fd/{opened.Value}");
            var pollResult = FanotifyNative.Instance.Poll(opened.Value, 0);
            var readBuffer = new byte[16];
            var readResult = FanotifyNative.Instance.Read(opened.Value, readBuffer, readBuffer.Length);
            var markResult = FanotifyNative.Instance.Mark(
                -1,
                FanotifyConstants.MarkAdd | FanotifyConstants.MarkFilesystem,
                FanotifyConstants.ProbeEventMask,
                FanotifyConstants.CurrentWorkingDirectory,
                directory.Path);
            var openByHandleResult = FanotifyNative.Instance.OpenByHandle(
                opened.Value,
                new byte[16],
                FanotifyConstants.OpenDirectoryFlags);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(hasFilesystemId, Is.True);
                Assert.That(resolvedLink, Is.Not.Null.And.Not.Empty);
                Assert.That(pollResult, Is.GreaterThanOrEqualTo(0));
                Assert.That(readResult, Is.EqualTo(-1));
                Assert.That(markResult.Value, Is.EqualTo(-1));
                Assert.That(markResult.ErrorNumber, Is.GreaterThan(0));
                Assert.That(openByHandleResult, Is.EqualTo(-1));
            }
        }
        finally
        {
            var closed = FanotifyNative.Instance.Close(opened.Value);
            Assert.That(closed, Is.Zero);
        }
    }

    [Test]
    [Category("RequiresRoot")]
    [Platform("Linux")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("linux")]
    public void Probe_RealFanotify_MarksAndUnmarksTemporaryFilesystem()
    {
        var result = FanotifyInterop.Probe(TempDirectory.SystemTempPath);
        if (result.RequiresElevation)
        {
            Assert.Inconclusive("Requires root or CAP_SYS_ADMIN");
            return;
        }

        Assert.That(result.Status, Is.EqualTo(FanotifyCapabilityStatus.Available));
    }
}
