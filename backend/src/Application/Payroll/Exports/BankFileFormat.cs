namespace HRNexus.Application.Payroll.Exports;

/// <summary>One payment the bank file asks the bank to make.</summary>
public sealed record BankPaymentRow(string StaffId, string Beneficiary, string BankName, string AccountNumber, decimal Amount);

/// <summary>Everything a bank file needs: the month and the payments. Formats lay this out; they never work anything out.</summary>
public sealed record BankFileInput(int Year, int Month, IReadOnlyList<BankPaymentRow> Rows);

/// <summary>
/// One bank's layout for the payment file. The company's bank has not been named yet (PRD question 3), so only the
/// generic CSV exists; a bank's own layout is a new class and one line in <see cref="BankFileFormats"/>.
/// </summary>
public interface IBankFileFormat
{
    /// <summary>What the request asks for (<c>?format=generic</c>).</summary>
    string Key { get; }
    string Extension { get; }
    string ContentType { get; }
    byte[] Build(BankFileInput input);
}

/// <summary>A plain CSV any bank portal's bulk upload or a person can work from: one row per payment, no header or footer line other than the column names.</summary>
public sealed class GenericBankFileFormat : IBankFileFormat
{
    public string Key => BankFileFormats.Generic;
    public string Extension => "csv";
    public string ContentType => "text/csv";

    public byte[] Build(BankFileInput input) =>
        CsvWriter.Build(
            ["Staff ID", "Beneficiary", "Bank", "Account number", "Amount", "Reference"],
            input.Rows.Select(r => (IReadOnlyList<string>)
            [
                CsvWriter.Text(r.StaffId), CsvWriter.Text(r.Beneficiary), CsvWriter.Text(r.BankName),
                CsvWriter.Text(r.AccountNumber), CsvWriter.Money(r.Amount), CsvWriter.Text($"Salary {input.Year}-{input.Month:D2}"),
            ]));
}

/// <summary>The bank layouts the product can write.</summary>
public static class BankFileFormats
{
    public const string Generic = "generic";

    private static readonly IReadOnlyList<IBankFileFormat> Known = [new GenericBankFileFormat()];

    /// <summary>The format asked for; none asked means the generic one. An unknown key is a 400.</summary>
    public static IBankFileFormat Resolve(string? key) =>
        Known.FirstOrDefault(f => string.Equals(f.Key, string.IsNullOrWhiteSpace(key) ? Generic : key.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown bank file format. Choose one of: {string.Join(", ", Known.Select(f => f.Key))}.");
}
