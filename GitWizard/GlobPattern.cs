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

        if (!pattern.Contains('*') && !pattern.Contains('?'))
        {
            return string.Equals(value, pattern, StringComparison.Ordinal);
        }

        var regexPattern = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(value, regexPattern, RegexOptions.None);
    }
}
