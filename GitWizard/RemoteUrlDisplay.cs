namespace GitWizard;

internal static class RemoteUrlDisplay
{
    /// <summary>
    /// Placeholder stored in <see cref="GitWizardRepository.RemoteUrls"/> when a scheme URL cannot be parsed safely.
    /// </summary>
    internal const string InvalidRemoteUrl = "[invalid remote URL]";

    internal static string WithoutUserInfo(string url) => Parse(url).DisplayUrl;

    internal static (string DisplayUrl, (string Account, string Path)? SshTarget) Parse(string url)
    {
        var addressOffset = 0;
        while (TryGetSchemePrefixLength(url.AsSpan(addressOffset), "::", out var prefixLength))
        {
            addressOffset += prefixLength;
        }

        var address = addressOffset == 0 ? url : url[addressOffset..];
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            (string Account, string Path)? sshTarget = null;
            if (uri.Scheme is "ssh" or "git+ssh" or "ssh+git")
            {
                var userInfo = uri.UserInfo;
                var separator = userInfo.AsSpan().IndexOf(':');
                // Git resolves ~/ on the server, so folding ~/../ here can identify a different repository.
                var original = new Uri(address, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
                sshTarget = (separator < 0 ? userInfo : userInfo[..separator], original.AbsolutePath);
            }

            if (uri.UserInfo.Length == 0)
            {
                return (url, sshTarget);
            }

            var sanitizedAddress = uri.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.UserInfo, UriFormat.UriEscaped);
            return (addressOffset == 0 ? sanitizedAddress : string.Concat(url.AsSpan(0, addressOffset), sanitizedAddress), sshTarget);
        }

        // Fail closed: an unparseable address is replaced when it has a Git scheme prefix, or when any '@' follows
        // a "://" anywhere in it (a raw password may contain '/'). Other scp syntax and paths stay as written.
        return (TryGetSchemePrefixLength(address, "://", out _) || HasUserInfoAfterSchemeDelimiter(url)
            ? InvalidRemoteUrl
            : url, null);
    }

    static bool HasUserInfoAfterSchemeDelimiter(string value)
    {
        var delimiterIndex = value.IndexOf("://", StringComparison.Ordinal);
        return delimiterIndex >= 0 && value.IndexOf('@', delimiterIndex + 3) >= 0;
    }

    static bool TryGetSchemePrefixLength(ReadOnlySpan<char> value, string delimiter, out int prefixLength)
    {
        var index = 0;
        while (index < value.Length && IsGitSchemeCharacter(value[index], index == 0))
        {
            index++;
        }

        if (index > 0 && value[index..].StartsWith(delimiter, StringComparison.Ordinal))
        {
            prefixLength = index + delimiter.Length;
            return true;
        }

        prefixLength = 0;
        return false;
    }

    // Matches Git's is_urlschemechar in url.c: [A-Za-z0-9][A-Za-z0-9+.-]*.
    static bool IsGitSchemeCharacter(char character, bool isFirst) =>
        char.IsAsciiLetterOrDigit(character) || (!isFirst && character is '+' or '-' or '.');

    internal static string InMessage(string message, string url, string displayUrl) =>
        string.Equals(url, displayUrl, StringComparison.Ordinal)
            ? message
            : message.Replace(url, displayUrl, StringComparison.Ordinal);
}
