using System.Text.RegularExpressions;

namespace NcSender.Server.Connection;

/// <summary>
/// Only simple, side-effect-free motion blocks may be sent ahead of their
/// acknowledgements. Modal changes, M-codes, expressions, macros and plugin
/// sentinels remain synchronization barriers.
/// </summary>
internal static partial class BufferedStreamingPolicy
{
    [GeneratedRegex(@"\([^)]*\)|;.*$", RegexOptions.Compiled)]
    private static partial Regex Comments();

    [GeneratedRegex(@"^N\d+\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LineNumber();

    [GeneratedRegex(@"(?<![A-Z])([GM])\s*0*([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex GmWords();

    [GeneratedRegex(@"(?<![A-Z])([A-Z])\s*([-+]?(?:\d+(?:\.\d*)?|\.\d+))", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex Words();

    public static bool IsEligibleJobLine(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (command.Contains("NCSENDER_", StringComparison.OrdinalIgnoreCase)
            || command.Contains("DONGLE", StringComparison.OrdinalIgnoreCase)
            || command.Contains("PLUGIN:", StringComparison.OrdinalIgnoreCase)
            || command.Contains("GATE_ABORT", StringComparison.OrdinalIgnoreCase))
            return false;

        var line = LineNumber().Replace(Comments().Replace(command, " "), "").Trim();
        if (line.Length == 0 || line.StartsWith('$') || line.StartsWith('%')
            || line.Contains('[') || line.Contains(']') || line.Contains('(')
            || line.Contains(')') || line.Contains(':'))
            return false;

        // A motion-only line may contain G0-G3, axis words and feedrate.
        foreach (Match match in GmWords().Matches(line))
        {
            var letter = char.ToUpperInvariant(match.Groups[1].Value[0]);
            if (letter != 'G') return false;
            if (!double.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var code)
                || code is not (0 or 1 or 2 or 3))
                return false;
        }

        var words = Words().Matches(line);
        if (words.Count == 0) return false;
        var hasAxisWord = false;
        foreach (Match match in words)
        {
            var letter = char.ToUpperInvariant(match.Groups[1].Value[0]);
            if (letter is not ('G' or 'X' or 'Y' or 'Z' or 'A' or 'B' or 'C' or 'U' or 'V' or 'W' or 'I' or 'J' or 'K' or 'R' or 'F'))
                return false;
            if (letter is 'X' or 'Y' or 'Z' or 'A' or 'B' or 'C' or 'U' or 'V' or 'W')
                hasAxisWord = true;
        }
        if (!hasAxisWord) return false;

        // Reject any unparsed letter/word so syntax we don't understand can
        // never accidentally be treated as a harmless motion block.
        var residue = Words().Replace(line, "");
        residue = GmWords().Replace(residue, "");
        return string.IsNullOrWhiteSpace(residue);
    }
}
