using HRNexus.Application.Payroll.Payslips;
using HRNexus.Infrastructure.Pdf;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;
using Xunit;

namespace HRNexus.Infrastructure.Tests;

/// <summary>
/// The payslip PDF itself. WHY: the PDF is what the person is paid against, so what it prints must be the run's
/// figures to the sen with the divisor shown, and the copy that leaves the server must not open without the password.
/// The text is read back out of the file with a separate PDF reader, so these tests fail if the layout drops a line.
/// </summary>
public class PayslipRendererTests
{
    private static readonly PdfSharpPayslipRenderer Renderer = new();

    private static PayslipDocument Sample() => new(
        "202610-ALICE", 2026, 10, "ALICE", "First ALICE",
        Earnings: [new("Basic salary", 3000m), new("Transport allowance", 150.50m)],
        DeductionsFromGross: [new("Unpaid leave (2 days)", 230.77m)],
        StatutoryAndTax: [new("EPF (employee)", 340.00m), new("PCB", 120m)],
        OtherDeductions: [new("Cash advance repayment", 200m)],
        EmployerContributions: [new("EPF (employer)", 390m)],
        UnpaidDays: [new(new DateOnly(2026, 10, 5), 1m, 115.38m), new(new DateOnly(2026, 10, 6), 1m, 115.39m)],
        Gross: 2919.73m, Net: 2259.73m, EmployerCost: 3309.73m,
        Divisor: 26m, HoursPerWorkingDay: 8m, IssuedAtUtc: new DateTime(2026, 11, 14, 9, 0, 0, DateTimeKind.Utc));

    private static string TextOf(byte[] pdf, string? password = null)
    {
        using var doc = PdfDocument.Open(pdf, new ParsingOptions { Passwords = password is null ? [] : [password] });
        return string.Join("\n", doc.GetPages().Select(p => p.Text));
    }

    [Fact]
    public void The_pdf_prints_the_number_the_person_every_line_and_the_frozen_totals_with_two_decimals()
    {
        var text = TextOf(Renderer.Render(Sample()));

        foreach (var expected in new[]
        {
            "202610-ALICE", "First ALICE", "ALICE", "October 2026",
            "Basic salary", "3,000.00", "Transport allowance", "150.50",
            "Unpaid leave (2 days)", "230.77", "EPF (employee)", "340.00", "PCB", "120.00",
            "Cash advance repayment", "200.00", "EPF (employer)", "390.00",
            "2,919.73", "2,259.73", "3,309.73",
        })
            Assert.Contains(expected, text);
    }

    [Fact]
    public void The_pdf_states_the_divisor_and_explains_each_unpaid_leave_day()
    {
        var text = TextOf(Renderer.Render(Sample()));

        Assert.Contains("26", text);
        Assert.Contains("divisor", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("05 Oct 2026", text);
        Assert.Contains("115.38", text);
        Assert.Contains("06 Oct 2026", text);
    }

    [Fact]
    public void A_payslip_with_no_unpaid_leave_has_no_unpaid_leave_section()
    {
        var doc = Sample() with { UnpaidDays = [], DeductionsFromGross = [] };
        Assert.DoesNotContain("Unpaid leave", TextOf(Renderer.Render(doc)));
    }

    [Fact]
    public void A_protected_pdf_opens_only_with_the_password()
    {
        var plain = Renderer.Render(Sample());
        var locked = Renderer.Protect(plain, "145678");

        Assert.Contains("202610-ALICE", TextOf(locked, "145678"));   // the right password reads the same payslip
        Assert.ThrowsAny<PdfDocumentEncryptedException>(() => TextOf(locked));               // none: refused
        Assert.ThrowsAny<PdfDocumentEncryptedException>(() => TextOf(locked, "000000"));     // a wrong one: refused
    }

    [Fact]
    public void A_protected_pdf_uses_aes_256_and_does_not_leave_the_figures_readable_in_the_bytes()
    {
        var locked = Renderer.Protect(Renderer.Render(Sample()), "145678");
        var raw = System.Text.Encoding.Latin1.GetString(locked);

        Assert.Contains("/Encrypt", raw);
        Assert.Contains("/AESV3", raw);                  // AES-256 crypt filter (PDF 2.0)
        Assert.DoesNotContain("2,259.73", raw);
        Assert.DoesNotContain("First ALICE", raw);
    }

    [Fact]
    public void The_stored_copy_is_not_protected_so_the_password_can_follow_a_corrected_ic_number()
    {
        var plain = Renderer.Render(Sample());
        Assert.DoesNotContain("/Encrypt", System.Text.Encoding.Latin1.GetString(plain));
    }

    [Fact]
    public void A_very_long_description_is_cut_short_so_it_never_prints_over_its_amount()
    {
        var longName = "Commission for the third quarter retail campaign at the Kuala Lumpur Sentral and Mid Valley outlets including the weekend roadshows " + new string('x', 150);
        var doc = Sample() with { Earnings = [new(longName, 4321.09m)] };

        var text = TextOf(Renderer.Render(doc));

        Assert.Contains("4,321.09", text);
        Assert.DoesNotContain(longName, text);                  // the whole 270 characters cannot fit on one line
        Assert.Contains("Commission for the third quarter", text); // but the start of it is still there
    }

    [Fact]
    public void A_blank_password_is_refused_because_it_would_lock_nothing()
    {
        Assert.Throws<ArgumentException>(() => Renderer.Protect(Renderer.Render(Sample()), " "));
    }
}
