using System.Reflection;
using Avalonia.Headless.NUnit;

namespace GitWizardTests.TestSupport;

/// <summary>
/// A fixture with a headless Avalonia test must be non-parallelizable. Each headless dispatch resets the
/// process-wide <c>Dispatcher.UIThread</c> and binds the platform afterwards; a thread outside the session
/// that reads it in between creates a dispatcher that cannot push a frame, and the test fails with
/// <see cref="PlatformNotSupportedException"/>.
/// </summary>
[TestFixture]
public class AvaloniaFixtureIsolationTests
{
    const BindingFlags AnyMethod =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    [Test]
    public void FixturesWithHeadlessTests_AreNonParallelizable()
    {
        var headless = typeof(AvaloniaFixtureIsolationTests).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && type.GetMethods(AnyMethod).Any(IsHeadlessTest))
            .ToList();

        var offenders = headless
            .Where(fixture => !fixture.IsDefined(typeof(NonParallelizableAttribute), inherit: true))
            .Select(fixture => fixture.FullName)
            .Order(StringComparer.Ordinal)
            .ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(headless, Is.Not.Empty, "The reflection walk found no headless Avalonia test.");
            Assert.That(offenders, Is.Empty,
                $"Add [NonParallelizable] to these fixtures:{Environment.NewLine}" +
                string.Join(Environment.NewLine, offenders));
        }
    }

    static bool IsHeadlessTest(MethodInfo method) =>
        method.IsDefined(typeof(AvaloniaTestAttribute), inherit: true)
        || method.IsDefined(typeof(AvaloniaTheoryAttribute), inherit: true);
}
