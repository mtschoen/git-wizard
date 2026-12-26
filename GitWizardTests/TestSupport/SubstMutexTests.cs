using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GitWizardTests.TestSupport;

[TestFixture]
[Platform("Win")]
[Category("OsSpecific")]
[SupportedOSPlatform("windows")]
sealed class SubstMutexTests
{
    [Test]
    public void NameFor_SeparatesAccounts()
    {
        var first = SubstMutex.NameFor(new SecurityIdentifier("S-1-5-21-1-2-3-1001"));
        var second = SubstMutex.NameFor(new SecurityIdentifier("S-1-5-21-1-2-3-1002"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.Not.EqualTo(second));
            Assert.That(first, Does.StartWith(@"Global\GitWizardTests.SubstDrive."));
            Assert.That(first, Does.EndWith("S-1-5-21-1-2-3-1001"));
        }
    }

    [Test]
    public void Open_GrantsTheCurrentAccountFullControlAndIsReopenable()
    {
        var account = WindowsIdentity.GetCurrent().User!;
        using var first = SubstMutex.Open();
        using var second = SubstMutex.Open();
        using var byExpectedName = MutexAcl.OpenExisting(SubstMutex.NameFor(account), MutexRights.FullControl);

        var rules = byExpectedName.GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<MutexAccessRule>()
            .ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rules, Has.Some.Matches<MutexAccessRule>(rule =>
                rule.IdentityReference.Equals(account)
                && rule.AccessControlType == AccessControlType.Allow
                && (rule.MutexRights & MutexRights.FullControl) == MutexRights.FullControl));
            Assert.That(rules.Select(rule => rule.IdentityReference), Has.None.EqualTo(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));
        }
    }
}
