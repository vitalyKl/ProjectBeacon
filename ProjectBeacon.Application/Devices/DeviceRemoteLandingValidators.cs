namespace ProjectBeacon.Application.Devices;

/// <summary>Pure validators for the GitHub repository, pull-request URL and SHA evidence shapes shared by the remote-landing handlers.</summary>
internal static class DeviceRemoteLandingValidators
{
    public static bool IsValidGitHubRepository(string? repository)
    {
        if (string.IsNullOrWhiteSpace(repository))
            return false;
        var parts = repository.Split('/');
        return parts.Length == 2
            && parts.All(part => part.Length is > 0 and <= 100
                && part.All(character => char.IsAsciiLetterOrDigit(character)
                    || character is '.' or '_' or '-'));
    }

    public static bool IsCanonicalPullRequestUrl(string? url, string repository, int number)
    {
        var expected = $"https://github.com/{repository}/pull/{number}";
        return Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            && string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(parsed.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            && string.Equals(parsed.AbsolutePath.TrimEnd('/'), $"/{repository}/pull/{number}", StringComparison.Ordinal)
            && string.IsNullOrEmpty(parsed.Query)
            && string.IsNullOrEmpty(parsed.Fragment)
            && string.Equals(url, expected, StringComparison.Ordinal);
    }

    public static bool IsGitSha(string? value) =>
        value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    public static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);
}