using System.Globalization;
using HRNexus.Application.Payroll.Payslips;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace HRNexus.Infrastructure.Pdf;

/// <summary>
/// Draws a payslip on A4 and locks a copy with a password. It only lays out what the document says: every figure was
/// worked out by the payroll run and is printed as given, so the PDF cannot disagree with the run.
/// The copy handed out uses AES-256 (the PDF 2.0 standard security handler), with a throwaway owner password so the
/// person's password cannot be used to change the file's permissions.
/// </summary>
public sealed class PdfSharpPayslipRenderer : IPayslipRenderer
{
    private const double Margin = 42;
    private const double Row = 15;
    private const string FontName = "PayslipSans";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public byte[] Render(PayslipDocument d)
    {
        // Only drawing needs a font. Handing out a stored payslip (Protect) works on bytes, so a machine without the font
        // can still serve payslips; only locking a run, which draws them, fails, and says what to install.
        PayslipFonts.Register();
        using var pdf = new PdfDocument();
        pdf.Info.Title = $"Payslip {d.Number}";
        pdf.Info.Author = "HRNexus";
        var ctx = new Page(pdf);

        var title = Font(18, bold: true);
        var bold = Font(10, bold: true);
        var body = Font(10);
        var small = Font(8.5);

        ctx.Text("Payslip", title, Margin);
        ctx.Text($"{d.Number}", bold, Margin, right: true);
        ctx.Down(24);
        ctx.Text($"{new DateTime(d.Year, d.Month, 1).ToString("MMMM yyyy", Inv)}", body, Margin);
        ctx.Down(Row);
        ctx.Text($"{d.Name}", bold, Margin);
        ctx.Text($"Staff ID: {d.StaffId}", body, Margin, right: true);
        ctx.Down(Row);
        ctx.Text("All amounts are in Malaysian Ringgit (RM).", small, Margin);
        ctx.Down(Row + 6);

        Section(ctx, "Earnings", d.Earnings, bold, body);
        if (d.DeductionsFromGross.Count > 0) Section(ctx, "Deductions from gross pay", d.DeductionsFromGross, bold, body);
        Total(ctx, "Gross pay", d.Gross, bold);
        Section(ctx, "Statutory deductions and tax", d.StatutoryAndTax, bold, body);
        if (d.OtherDeductions.Count > 0) Section(ctx, "Other deductions", d.OtherDeductions, bold, body);
        Total(ctx, "Net pay", d.Net, bold);

        if (d.EmployerContributions.Count > 0)
        {
            Section(ctx, "Employer contributions (paid by the company, not deducted from you)", d.EmployerContributions, bold, body);
            Total(ctx, "Total employer cost", d.EmployerCost, bold);
        }

        // How the unpaid-leave deduction was worked out, so the person can check it.
        ctx.Need(Row * 3);
        ctx.Text("How this was worked out", bold, Margin);
        ctx.Down(Row);
        ctx.Text(d.UnpaidDays.Count > 0
            ? $"Pay is a monthly salary. Each day of unpaid leave is deducted at monthly basic salary ÷ {Trim(d.Divisor)} (the divisor), a working day being {Trim(d.HoursPerWorkingDay)} hours."
            : $"Pay is a monthly salary. A day of pay is worked out as monthly basic salary ÷ {Trim(d.Divisor)} (the divisor), a working day being {Trim(d.HoursPerWorkingDay)} hours.", small, Margin);
        ctx.Down(Row);
        foreach (var day in d.UnpaidDays)
        {
            ctx.Need(Row);
            ctx.Text($"{day.Date.ToString("dd MMM yyyy", Inv)}: {Trim(day.Days)} day(s) of unpaid leave", body, Margin);
            ctx.Text(Money(day.Amount), body, Margin, right: true);
            ctx.Down(Row);
        }

        ctx.Down(Row);
        ctx.Need(Row * 2);
        ctx.Text($"Issued {d.IssuedAtUtc.ToString("dd MMM yyyy", Inv)}. This payslip is confidential: it opens with the last 6 digits of your IC number (passport number if you have no IC).", small, Margin);

        ctx.Dispose();
        using var ms = new MemoryStream();
        pdf.Save(ms);
        return ms.ToArray();
    }

    public byte[] Protect(byte[] pdf, string password)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("A password is needed to lock the payslip.");
        using var input = new MemoryStream(pdf);
        using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        var security = doc.SecuritySettings;
        security.UserPassword = password;
        // The owner password only controls permissions; it is random, never stored, so nobody can use it to lift the lock.
        security.OwnerPassword = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        security.PermitModifyDocument = false;
        security.PermitAnnotations = false;
        security.PermitAssembleDocument = false;
        security.PermitExtractContent = false;
        doc.SecurityHandler.SetEncryptionToV5();
        using var output = new MemoryStream();
        doc.Save(output);
        return output.ToArray();
    }

    // ── layout helpers ──────────────────────────────────────────────────────────

    private static void Section(Page ctx, string heading, IReadOnlyList<PayslipLine> lines, XFont bold, XFont body)
    {
        ctx.Need(Row * 2);
        ctx.Text(heading, bold, Margin);
        ctx.Down(Row);
        foreach (var l in lines)
        {
            ctx.Need(Row);
            // A description can be 300 characters: cut it so it never runs under its amount.
            ctx.Text(ctx.Fit(l.Description, body, ctx.Width - Margin * 2 - 8 - ctx.MeasureWidth(Money(l.Amount), body) - 16), body, Margin + 8);
            ctx.Text(Money(l.Amount), body, Margin, right: true);
            ctx.Down(Row);
        }
        ctx.Down(6);
    }

    private static void Total(Page ctx, string label, decimal amount, XFont bold)
    {
        ctx.Need(Row + 8);
        ctx.Line();
        ctx.Down(4);
        ctx.Text(label, bold, Margin);
        ctx.Text(Money(amount), bold, Margin, right: true);
        ctx.Down(Row + 8);
    }

    private static XFont Font(double size, bool bold = false) =>
        new(FontName, size, bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);

    private static string Money(decimal amount) => amount.ToString("N2", Inv);

    /// <summary>26 not 26.0000: the divisor and hours are stored with scale but read as ordinary numbers.</summary>
    private static string Trim(decimal value) => value.ToString("0.####", Inv);

    /// <summary>The page being drawn and where the next line goes; starts a new page when the next row would not fit.</summary>
    private sealed class Page : IDisposable
    {
        private readonly PdfDocument _pdf;
        private PdfPage _page;
        private XGraphics _gfx;
        private double _y = Margin;

        public Page(PdfDocument pdf)
        {
            _pdf = pdf;
            (_page, _gfx) = NewPage();
        }

        private (PdfPage, XGraphics) NewPage()
        {
            var p = _pdf.AddPage();
            p.Size = PdfSharp.PageSize.A4;
            return (p, XGraphics.FromPdfPage(p));
        }

        public void Need(double height)
        {
            if (_y + height <= _page.Height.Point - Margin) return;
            _gfx.Dispose();
            (_page, _gfx) = NewPage();
            _y = Margin;
        }

        public void Down(double amount) => _y += amount;

        public double Width => _page.Width.Point;

        public double MeasureWidth(string text, XFont font) => _gfx.MeasureString(text, font).Width;

        /// <summary>The text as it is, or cut with "..." so that it is no wider than <paramref name="maxWidth"/>.</summary>
        public string Fit(string text, XFont font, double maxWidth)
        {
            if (MeasureWidth(text, font) <= maxWidth) return text;
            var cut = text;
            while (cut.Length > 1 && MeasureWidth(cut + "...", font) > maxWidth) cut = cut[..^1];
            return cut.TrimEnd() + "...";
        }

        public void Text(string text, XFont font, double x, bool right = false)
        {
            if (right)
            {
                var width = _gfx.MeasureString(text, font).Width;
                _gfx.DrawString(text, font, XBrushes.Black, _page.Width.Point - Margin - width, _y + font.Size);
            }
            else _gfx.DrawString(text, font, XBrushes.Black, x, _y + font.Size);
        }

        public void Line() =>
            _gfx.DrawLine(XPens.Gray, Margin, _y, _page.Width.Point - Margin, _y);

        public void Dispose() => _gfx.Dispose();
    }
}
