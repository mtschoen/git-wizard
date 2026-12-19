using System.Text.RegularExpressions;

namespace GitWizard;

static class GlobPattern
{
    internal static bool IsMatch(string value, string pattern)
    {
        if (pattern == "*")
        {
            return true;
        }

        if (pattern.AsSpan().IndexOfAny('*', '?') < 0)
        {
            return string.Equals(value, pattern, StringComparison.Ordinal);
        }

        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace(@"\*", ".*", StringComparison.Ordinal)
            .Replace(@"\?", ".", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(value, regexPattern, RegexOptions.None);
    }
}
