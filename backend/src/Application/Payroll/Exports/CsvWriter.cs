using System.Globalization;
using System.Text;

namespace HRNexus.Application.Payroll.Exports;

/// <summary>
/// Writes the cells of a CSV file. Every exported file goes through here, so one rule protects them all: a text cell that
/// a spreadsheet could read as a formula (it starts with =, +, -, @, a tab or a carriage return) gets a leading
/// apostrophe, which makes Excel and Sheets show it as plain text. A staff ID or an account holder typed by a person is
/// untrusted input, and the file is opened by someone who trusts it.
/// </summary>
public static class CsvWriter
{
    public const string NewLine = "\r\n";

    private static readonly char[] FormulaStarts = ['=', '+', '-', '@', '\t', '\r'];
    private static readonly char[] NeedsQuotes = [',', '"', '\r', '\n'];

    /// <summary>A text cell: made safe against formulas, then quoted when it holds a comma, a quote or a line break.</summary>
    public static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var cell = Array.IndexOf(FormulaStarts, value[0]) >= 0 ? "'" + value : value;
        return cell.IndexOfAny(NeedsQuotes) >= 0 ? "\"" + cell.Replace("\"", "\"\"") + "\"" : cell;
    }

    /// <summary>
    /// A money cell: two decimals, a dot, no thousands separator, whatever the server's culture. It is never given the
    /// formula prefix: a number written by code is not text anyone typed (and "-12.30" must stay a number).
    /// </summary>
    public static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>The whole file as UTF-8 with a byte-order mark (so Excel reads names correctly). Cells must already be written with <see cref="Text"/> or <see cref="Money"/>.</summary>
    public static byte[] Build(IReadOnlyList<string> header, IEnumerable<IReadOnlyList<string>> rows)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(',', header)).Append(NewLine);
        foreach (var row in rows) sb.Append(string.Join(',', row)).Append(NewLine);
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }
}
