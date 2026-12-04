using HRNexus.Domain.Entities;
using HRNexus.Domain.Payroll;

namespace HRNexus.Application.Payroll.Payslips;

/// <summary>One printed line of a payslip: what it is and how much. The amount is never negative; the group says which way it counts.</summary>
public sealed record PayslipLine(string Description, decimal Amount);

/// <summary>A day of unpaid leave and what was taken for it, so the payslip can explain the deduction.</summary>
public sealed record PayslipUnpaidDay(DateOnly Date, decimal Days, decimal Amount);

/// <summary>
/// Everything a payslip prints, taken from the frozen figures of a locked run (never recalculated). The renderer only
/// lays this out; it does no arithmetic, so the PDF cannot disagree with the run.
/// </summary>
public sealed record PayslipDocument(
    string Number, int Year, int Month, string StaffId, string Name,
    IReadOnlyList<PayslipLine> Earnings,
    IReadOnlyList<PayslipLine> DeductionsFromGross,
    IReadOnlyList<PayslipLine> StatutoryAndTax,
    IReadOnlyList<PayslipLine> OtherDeductions,
    IReadOnlyList<PayslipLine> EmployerContributions,
    IReadOnlyList<PayslipUnpaidDay> UnpaidDays,
    decimal Gross, decimal Net, decimal EmployerCost,
    decimal Divisor, decimal HoursPerWorkingDay, DateTime IssuedAtUtc);

/// <summary>Draws a payslip and locks a copy for download. Implemented with a PDF library in Infrastructure.</summary>
public interface IPayslipRenderer
{
    /// <summary>The payslip as an ordinary PDF (the copy kept on the server).</summary>
    byte[] Render(PayslipDocument document);

    /// <summary>The same PDF, encrypted so that it opens only with <paramref name="password"/> (the copy handed out).</summary>
    byte[] Protect(byte[] pdf, string password);
}

public static class PayslipBuilder
{
    /// <summary>Builds the document of one person's frozen line. The line must be calculated and not left out.</summary>
    public static PayslipDocument Build(PayrollRun run, PayrollRunLine line, DateTime issuedAtUtc)
    {
        if (line.Excluded) throw new InvalidOperationException("A person who was left out of the run has no payslip.");
        List<PayslipLine> Of(params LineSection[] sections) =>
            line.Items.Where(i => sections.Contains(i.Section)).OrderBy(i => i.Order).Select(i => new PayslipLine(i.Description, i.Amount)).ToList();

        return new PayslipDocument(
            Payslip.NumberFor(run.Year, run.Month, line.StaffId), run.Year, run.Month, line.StaffId, line.Name,
            Of(LineSection.Earning),
            Of(LineSection.GrossDeduction),
            Of(LineSection.EmployeeStatutory, LineSection.Tax),
            Of(LineSection.OtherDeduction),
            Of(LineSection.EmployerContribution),
            line.UnpaidDays.OrderBy(d => d.Date).Select(d => new PayslipUnpaidDay(d.Date, d.Days, d.DeductionAmount)).ToList(),
            line.Gross, line.Net, line.EmployerCost, run.Divisor, run.HoursPerWorkingDay, issuedAtUtc);
    }
}
