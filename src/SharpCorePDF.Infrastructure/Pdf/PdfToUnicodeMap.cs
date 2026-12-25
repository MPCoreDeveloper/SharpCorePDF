using System.Globalization;

namespace SharpCorePDF.Infrastructure.Pdf;

/// <summary>
/// The Unicode values a <c>ToUnicode</c> CMap states for the codes of a font.
/// </summary>
/// <remarks>
/// The map is read for one clause: ISO 19005-2 6.2.11.7.2-2, which forbids a code whose Unicode value is zero or
/// one of the two byte-order marks. A <c>begincidchar</c> section belongs to a CMap of a composite font's
/// encoding and is ignored here; only <c>bfchar</c> and <c>bfrange</c> state Unicode values.
/// </remarks>
internal sealed class PdfToUnicodeMap
{
    private readonly Dictionary<(int Length, int Code), int> single = [];
    private readonly List<(int Length, int Low, int High, int Unicode)> ranges = [];

    private PdfToUnicodeMap()
    {
    }

    /// <summary>Reads the map a <c>ToUnicode</c> stream states.</summary>
    /// <param name="data">The bytes of the decoded stream.</param>
    /// <returns>The map, or <see langword="null"/> when the bytes state no mapping.</returns>
    public static PdfToUnicodeMap? Read(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var map = new PdfToUnicodeMap();
        var section = 0;
        var operands = new List<string>(4);

        foreach (var token in PdfCMapTokens.Split(data))
        {
            switch (token)
            {
                case "beginbfchar":
                    section = 1;
                    operands.Clear();
                    continue;

                case "beginbfrange":
                    section = 2;
                    operands.Clear();
                    continue;

                case "endbfchar" or "endbfrange":
                    section = 0;
                    operands.Clear();
                    continue;

                case "[" or "]" or "{":
                    continue;
            }

            if (section == 0)
            {
                continue;
            }

            operands.Add(token);

            if (section == 1 && operands.Count == 2)
            {
                map.AddChar(operands[0], operands[1]);
                operands.Clear();
            }
            else if (section == 2 && operands.Count == 3 && operands[2] != "[")
            {
                map.AddRange(operands[0], operands[1], operands[2]);
                operands.Clear();
            }
        }

        return map.single.Count > 0 || map.ranges.Count > 0 ? map : null;
    }

    /// <summary>Finds the Unicode value a code maps to.</summary>
    /// <param name="code">The code, read big-endian from its bytes.</param>
    /// <param name="length">How many bytes the code takes.</param>
    /// <returns>The Unicode value, or <see langword="null"/> when the map states none.</returns>
    public int? UnicodeOf(int code, int length)
    {
        if (single.TryGetValue((length, code), out var value))
        {
            return value;
        }

        foreach (var entry in ranges)
        {
            if (entry.Length == length && code >= entry.Low && code <= entry.High)
            {
                return entry.Unicode + (code - entry.Low);
            }
        }

        return null;
    }

    /// <summary>Adds one <c>bfchar</c> entry.</summary>
    /// <param name="code">The code, as a hexadecimal string token.</param>
    /// <param name="unicode">The Unicode value, as a hexadecimal string token.</param>
    private void AddChar(string code, string unicode)
    {
        if (HexValue(code) is not { } value || HexValue(unicode) is not { } mapped)
        {
            return;
        }

        single[(HexLength(code) / 2, value)] = mapped;
    }

    /// <summary>Adds one <c>bfrange</c> entry, which maps consecutive codes to consecutive Unicode values.</summary>
    /// <param name="low">The first code of the range, as a hexadecimal string token.</param>
    /// <param name="high">The last code of the range, as a hexadecimal string token.</param>
    /// <param name="unicode">The Unicode value of the first code, as a hexadecimal string token.</param>
    private void AddRange(string low, string high, string unicode)
    {
        if (HexValue(low) is not { } first || HexValue(high) is not { } last
            || HexValue(unicode) is not { } mapped || last < first)
        {
            return;
        }

        ranges.Add((HexLength(low) / 2, first, last, mapped));
    }

    /// <summary>Reads the value of a hexadecimal string token.</summary>
    /// <param name="token">The token, such as <c>&lt;0041&gt;</c>.</param>
    /// <returns>The value, or <see langword="null"/> when the token is not a hexadecimal string.</returns>
    private static int? HexValue(string token) =>
        HexLength(token) is > 0 and <= 8
            ? int.Parse(token.AsSpan(1, token.Length - 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : null;

    /// <summary>Reads how many hexadecimal digits a token holds.</summary>
    /// <param name="token">The token.</param>
    /// <returns>The number of digits, or zero when the token is not a hexadecimal string.</returns>
    private static int HexLength(string token)
    {
        if (token.Length < 2 || token[0] != '<' || token[^1] != '>')
        {
            return 0;
        }

        foreach (var digit in token.AsSpan(1, token.Length - 2))
        {
            if (!Uri.IsHexDigit(digit))
            {
                return 0;
            }
        }

        return token.Length - 2;
    }
}
