using System.Reflection;
using NUnit.Framework.Interfaces;

namespace GitWizardTests.TestSupport;

/// <summary>
/// A test that an NUnit attribute restricts to some operating systems must carry the OsSpecific category, so
/// that filtering on the category separates it from the tests any operating system can run. Run-time guards
/// are not visible to reflection and are marked by hand.
/// </summary>
[TestFixture]
public class OsSpecificCategoryTests
{
    const string OsSpecific = "OsSpecific";

    const BindingFlags AnyMethod =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    [Test]
    public void AttributeRestrictedTests_CarryTheOsSpecificCategory()
    {
        var restricted = typeof(OsSpecificCategoryTests).Assembly.GetTypes()
            .Where(type => !type.IsAbstract || type.IsSealed)
            .SelectMany(fixture => fixture.GetMethods(AnyMethod).Select(method => (Fixture: fixture, Method: method)))
            .Where(test => IsTest(test.Method) && IsRestricted(test.Fixture, test.Method))
            .ToList();

        var offenders = restricted
            .Where(test => !IsMarked(test.Fixture) && !IsMarked(test.Method))
            .Select(test => $"{test.Fixture.FullName}.{test.Method.Name}")
            .Order(StringComparer.Ordinal)
            .ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restricted, Is.Not.Empty, "The reflection walk found no platform-restricted test.");
            Assert.That(offenders, Is.Empty,
                $"Add [Category(\"{OsSpecific}\")] to these tests or their fixtures:{Environment.NewLine}" +
                string.Join(Environment.NewLine, offenders));
        }
    }

    static bool IsTest(MethodInfo method) =>
        method.GetCustomAttributes(inherit: true).Any(attribute => attribute is ISimpleTestBuilder or ITestBuilder);

    static bool IsRestricted(Type fixture, MethodInfo method) =>
        fixture.IsDefined(typeof(PlatformAttribute), inherit: true)
        || method.IsDefined(typeof(PlatformAttribute), inherit: true)
        || method.GetCustomAttributes<TestCaseAttribute>(inherit: true)
            .Any(testCase => testCase.IncludePlatform is not null || testCase.ExcludePlatform is not null);

    static bool IsMarked(MemberInfo member) =>
        member.GetCustomAttributes<CategoryAttribute>(inherit: true).Any(category => category.Name == OsSpecific);
}
