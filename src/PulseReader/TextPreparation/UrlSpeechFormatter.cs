using System.Text.RegularExpressions;

namespace PulseReader.TextPreparation;

internal static partial class UrlSpeechFormatter
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Prefix = @"(?:https?://|www\.|(?:[a-z0-9-]{1,63}\.)?discord(?:app)?\.com/channels/)";
    private const int MaximumReadableAddressLength = 60;

    internal static int AdjustHardSplit(string text, int start, int split, int end)
    {
        var prefix = text.AsSpan(start, split - start);
        foreach (var match in AddressPattern().EnumerateMatches(prefix))
        {
            if (match.Index + match.Length != prefix.Length) continue;
            var address = AddressPattern().Match(text, start + match.Index, end - start - match.Index);
            return address.Index + address.Length;
        }
        return split;
    }

    // A selection of one or more addresses is an explicit request to hear
    // them, even when they contain opaque IDs or tracking parameters.
    internal static bool IsAddressSelection(string text)
    {
        var end = 0;
        foreach (var match in AddressPattern().EnumerateMatches(text))
        {
            if (!IsSeparator(text.AsSpan(end, match.Index - end))) return false;
            end = match.Index + match.Length;
        }
        return end > 0 && IsSeparator(text.AsSpan(end));

        static bool IsSeparator(ReadOnlySpan<char> gap)
        {
            foreach (var c in gap)
                if (!char.IsWhiteSpace(c) && c is not (',' or ';' or '<' or '>' or '(' or ')' or '"' or '\u0060'
                    or '-' or '*' or '\u2022'))
                    return false;
            return true;
        }
    }

    internal static string KeepLabels(string text)
    {
        text = MarkdownLink().Replace(text, "${label}");
        text = AutoLink().Replace(text, "${address}");
        // Some clipboard providers append a destination to the display
        // text. Only omit a parenthetical address when it follows text.
        return ParentheticalLink().Replace(text, match =>
            IsNoisy(Location(match.Groups["address"].Value)) ? "" : match.Value);
    }

    internal static string Speak(string value, bool fullAddress)
    {
        if (fullAddress) return ReadLiteral(value);
        var address = value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '\'', '\u2019', '\u201d');
        var suffix = value[address.Length..];
        var location = Location(address);
        if (IsNoisy(location))
        {
            if (!Uri.TryCreate("https://" + location, UriKind.Absolute, out var uri) || uri.Host.Length == 0
                || IsNoisy(uri.Host)) return "link" + suffix;
            var host = uri.Host;
            if (host is "discord.com" or "discordapp.com" or "discord.gg"
                || host.EndsWith(".discord.com", StringComparison.Ordinal))
                return "Discord link" + suffix;
            return "link to " + ReadHost(host) + suffix;
        }

        location = location.TrimEnd('/');
        var path = location.AsSpan().IndexOfAny('/', '?', '#');
        if (path < 0) return ReadHost(location) + suffix;
        var tail = ReadLiteral(location[path..]).Replace("/", " slash ", StringComparison.Ordinal)
            .Replace("#", " hash ", StringComparison.Ordinal);
        return ReadHost(location[..path]) + " " + tail.Trim() + suffix;
    }

    private static string Location(string address) =>
        address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? address[8..]
        : address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? address[7..] : address;

    private static bool IsNoisy(string location) =>
        location.Length > MaximumReadableAddressLength || OpaquePart().IsMatch(location);

    private static string ReadHost(string host) => ReadLiteral(host).Replace(".", " dot ", StringComparison.Ordinal);

    private static string ReadLiteral(string value) => value
        .Replace("://", " colon ", StringComparison.Ordinal)
        .Replace("-", " dash ", StringComparison.Ordinal)
        .Replace("?", " question mark ", StringComparison.Ordinal)
        .Replace("=", " equals ", StringComparison.Ordinal)
        .Replace("&", " and ", StringComparison.Ordinal);

    [GeneratedRegex(@"(?<![\w@])" + Prefix + @"[^\s<>""\u0060]+", IgnoreCase)]
    internal static partial Regex AddressPattern();

    [GeneratedRegex(@"\[(?<label>[^\[\]\r\n]+)\]\(\s*<?" + Prefix
        + @"(?:[^\s<>()]|\([^\s()]*\))+>?(?:\s+""[^""]*"")?\s*\)", IgnoreCase)]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"(?<=\w)[ \t]+\((?<address>" + Prefix + @"[^\s()]+)\)", IgnoreCase)]
    private static partial Regex ParentheticalLink();

    [GeneratedRegex(@"<(?<address>" + Prefix + @"[^\s<>]+)>", IgnoreCase)]
    private static partial Regex AutoLink();

    [GeneratedRegex(@"\d{7,}|[a-z0-9_-]{24,}|(?:%[0-9a-f]{2}){3,}|[?&](?:utm_\w+|gclid|fbclid|token|signature)=|@", IgnoreCase)]
    private static partial Regex OpaquePart();
}
