namespace GitWizardTests.TestSupport;

using System.Xml.Linq;

/// <summary>
/// Test waits carry no timeout of their own (issue 841); the VSTest blame hang collector is the only
/// bound. These checks fail when either runsettings file the test project selects stops enabling it.
/// </summary>
public class HangBoundRunSettingsTests
{
    const string PlainSettingsFile = "GitWizardTests.runsettings";
    const string CoverageSettingsFile = "coverlet.runsettings";

    static string TestProjectPath(string fileName) => Path.Combine(SourceTree.RepositoryRoot, "GitWizardTests", fileName);

    static bool IsEnabled(XElement element) =>
        string.Equals((string?)element.Attribute("enabled"), "True", StringComparison.OrdinalIgnoreCase);

    [TestCase(PlainSettingsFile)]
    [TestCase(CoverageSettingsFile)]
    public void RunSettings_EnableBlameLoggerAndFullDumpHangCollector(string settingsFile)
    {
        var settings = XDocument.Load(TestProjectPath(settingsFile));

        var blameLogger = settings.Descendants("Logger")
            .Where(logger => (string?)logger.Attribute("friendlyName") == "blame")
            .ToList();
        var blameCollector = settings.Descendants("DataCollector")
            .Where(collector => (string?)collector.Attribute("friendlyName") == "blame")
            .ToList();
        var hangConfiguration = blameCollector.Where(IsEnabled)
            .SelectMany(collector => collector.Descendants("CollectDumpOnTestSessionHang"))
            .ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blameLogger.Count(IsEnabled), Is.EqualTo(1), "enabled blame logger");
            Assert.That(blameCollector.Count(IsEnabled), Is.EqualTo(1), "enabled blame data collector");
            Assert.That(hangConfiguration, Has.Count.EqualTo(1), "hang collector configuration");
            Assert.That((string?)hangConfiguration.SingleOrDefault()?.Attribute("TestTimeout"), Is.EqualTo("10m"));
            Assert.That((string?)hangConfiguration.SingleOrDefault()?.Attribute("HangDumpType"), Is.EqualTo("Full"));
        }
    }

    [Test]
    public void TestProject_SelectsBothSettingsFiles()
    {
        var project = XDocument.Load(TestProjectPath("GitWizardTests.csproj"));

        var selections = project.Descendants("RunSettingsFilePath")
            .Select(selection => (Path: selection.Value.Replace('\\', '/'),
                Condition: selection.Attribute("Condition")?.Value))
            .ToList();

        (string Path, string? Condition)[] expected =
        [
            ($"$(MSBuildProjectDirectory)/{PlainSettingsFile}", null),
            ($"$(MSBuildProjectDirectory)/{CoverageSettingsFile}", "'$(CI_COLLECT_COVERAGE)' != 'false'")
        ];
        Assert.That(selections, Is.EqualTo(expected), "the coverage override must follow the plain setting");
    }
}
