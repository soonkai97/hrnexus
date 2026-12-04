using PdfSharp.Fonts;

namespace HRNexus.Infrastructure.Pdf;

/// <summary>
/// PDFsharp does not ship fonts for Linux, so the payslip draws with Liberation Sans (metric-compatible with Arial,
/// open licence) read from the machine: the API image installs the <c>fonts-liberation</c> package. On a developer's
/// Windows machine Arial is used instead. When neither is found the payslip cannot be drawn and the error says what
/// to install; it never falls back to a font that would print the wrong glyphs for names.
/// </summary>
internal sealed class PayslipFonts : IFontResolver
{
    private const string Family = "PayslipSans";
    private const string Regular = "payslip-regular";
    private const string Bold = "payslip-bold";
    private static readonly object Gate = new();
    private static bool _registered;

    // Folder, regular file, bold file. The first folder that has both is used.
    private static readonly (string Dir, string Regular, string Bold)[] Candidates =
    [
        ("/usr/share/fonts/truetype/liberation", "LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf"),
        ("/usr/share/fonts/liberation", "LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf"),
        ("/usr/share/fonts/liberation-sans", "LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf"),
        (Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf", "arialbd.ttf"),
    ];

    private readonly byte[] _regular;
    private readonly byte[] _bold;

    private PayslipFonts(byte[] regular, byte[] bold) { _regular = regular; _bold = bold; }

    public static void Register()
    {
        lock (Gate)
        {
            if (_registered) return;
            foreach (var (dir, regular, bold) in Candidates)
            {
                if (string.IsNullOrEmpty(dir)) continue;
                var r = Path.Combine(dir, regular);
                var b = Path.Combine(dir, bold);
                if (!File.Exists(r) || !File.Exists(b)) continue;
                GlobalFontSettings.FontResolver = new PayslipFonts(File.ReadAllBytes(r), File.ReadAllBytes(b));
                _registered = true;
                return;
            }
            throw new InvalidOperationException(
                "No font was found to draw payslips. Install the fonts-liberation package (Debian/Ubuntu) on the machine that runs the API.");
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic) =>
        string.Equals(familyName, Family, StringComparison.OrdinalIgnoreCase)
            ? new FontResolverInfo(isBold ? Bold : Regular)
            : null;

    public byte[]? GetFont(string faceName) => faceName switch { Regular => _regular, Bold => _bold, _ => null };
}
