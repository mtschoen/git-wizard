using System.Text.Json;
using GitWizard;

namespace GitWizardTests;

public class OrdinalSortedDictionaryConverterTests
{
    [TestCase("[]", "StartArray")]
    [TestCase("\"text\"", "String")]
    [TestCase("7", "Number")]
    public void Deserialize_RepositoriesThatIsNotAnObject_ThrowsNamingTheToken(string repositoriesJson, string tokenType)
    {
        var exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize<GitWizardReport>($$"""{"Repositories": {{repositoriesJson}}}"""));

        Assert.That(exception.Message, Does.Contain($"Expected StartObject token when reading SortedDictionary`2, got {tokenType}."));
    }

    [TestCase("""{"Repositories": {"/repo/one": {}""")]
    [TestCase("""{"Repositories": {"/repo/one":""")]
    [TestCase("""{"Repositories": {""")]
    public void Deserialize_TruncatedRepositories_IsRejectedAsMalformed(string truncatedJson) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GitWizardReport>(truncatedJson));
}
