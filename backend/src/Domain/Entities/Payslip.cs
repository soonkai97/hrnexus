namespace HRNexus.Domain.Entities;

/// <summary>
/// A person's payslip for one locked month: the PDF as it was issued. It is created when the run locks and removed
/// when the run is reopened, so a payslip exists only for figures that were paid. The number is
/// <c>YYYYMM-&lt;staffId&gt;</c>, so locking the same month again after a reopen issues the same number.
/// The PDF is held as base64 text and encrypted at rest (see PayslipConfiguration); the downloaded copy is a second,
/// password-protected PDF made from it, so this stored copy never leaves the server.
/// </summary>
public class Payslip
{
    public Guid     Id          { get; private set; }
    public Guid     RunId       { get; private set; }
    public Guid     EmployeeId  { get; private set; }
    public string   Number      { get; private set; } = default!;
    public int      Year        { get; private set; }
    public int      Month       { get; private set; }
    /// <summary>The issued PDF, base64. Encrypted at rest.</summary>
    public string   Content     { get; private set; } = default!;
    public DateTime IssuedAt    { get; private set; }

    private Payslip() { }

    public static string NumberFor(int year, int month, string staffId) => $"{year:D4}{month:D2}-{staffId}";

    public static Payslip Create(Guid runId, Guid employeeId, int year, int month, string staffId, byte[] pdf, DateTime issuedAt)
    {
        if (pdf.Length == 0) throw new ArgumentException("A payslip needs its PDF.");
        if (string.IsNullOrWhiteSpace(staffId)) throw new ArgumentException("A payslip needs the person's Staff ID.");
        return new Payslip
        {
            Id = Guid.NewGuid(), RunId = runId, EmployeeId = employeeId, Year = year, Month = month,
            Number = NumberFor(year, month, staffId), Content = Convert.ToBase64String(pdf), IssuedAt = issuedAt,
        };
    }

    public byte[] Pdf() => Convert.FromBase64String(Content);
}
