using GitWizard.Watch;

namespace GitWizardTests.Watch;

[TestFixture]
public class WatchKeyComparerTests
{
    [Test]
    public void Null_IsDifferentFromAnyKey_AndEqualToNull()
    {
        var comparer = WatchKeyComparer.Instance;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(comparer.Equals(null, "C"), Is.False);
            Assert.That(comparer.Equals("C", null), Is.False);
            Assert.That(comparer.Equals(null, null), Is.True);
        }
    }

    [Test]
    public void DriveKeysFoldCase_AndSlashKeysCompareOrdinally()
    {
        var comparer = WatchKeyComparer.Instance;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(comparer.Equals("c", "C"), Is.True);
            Assert.That(comparer.GetHashCode("c"), Is.EqualTo(comparer.GetHashCode("C")));
            Assert.That(comparer.Equals("/Repos", "/repos"), Is.False);
            Assert.That(comparer.Equals("/repos", "/repos"), Is.True);
            Assert.That(comparer.Equals("/Repos", "C"), Is.False);
        }
    }
}
