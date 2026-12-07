using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Cross-process lock that serializes <c>subst</c> drive-letter selection. Windows local DOS-device
/// mappings are per logon session (LocalSystem uses the global namespace), so scoping the lock by
/// account SID is a conservative scope for local mappings: its name carries the account SID and its
/// access control list grants that SID full control. Without an explicit security descriptor, Windows
/// takes the mutex's default ACL from the creator's token. A second account opening the same
/// <c>Global\</c> mutex can get <see cref="UnauthorizedAccessException"/> if that ACL does not grant
/// the requested access.
/// </summary>
[SupportedOSPlatform("windows")]
static class SubstMutex
{
    const string NamePrefix = @"Global\GitWizardTests.SubstDrive.";

    internal static string NameFor(SecurityIdentifier account) => NamePrefix + account.Value;

    internal static Mutex Open()
    {
        var account = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("The current Windows identity has no user SID for the subst mutex.");
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(account, MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(initiallyOwned: false, NameFor(account), out _, security);
    }
}
