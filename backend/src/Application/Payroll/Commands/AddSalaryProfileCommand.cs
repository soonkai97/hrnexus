using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Payroll.Commands.Run;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Payroll.Commands;

/// <summary>Adds a row to a person's salary history (a raise, a correction, the first salary). Never edits a row.</summary>
public record AddSalaryProfileCommand(
    Guid     EmployeeId,
    decimal  BasicSalary,
    string   PayFrequency,
    DateOnly EffectiveFrom,
    string?  BankName,
    string?  BankAccount,
    string?  BankHolder,
    PayrollActor By) : IRequest<Guid>;

public class AddSalaryProfileCommandHandler(IAppDbContext db, IAuditService audit, ICurrentUserService currentUser)
    : IRequestHandler<AddSalaryProfileCommand, Guid>
{
    public async Task<Guid> Handle(AddSalaryProfileCommand req, CancellationToken ct)
    {
        if (req.BasicSalary <= 0 || req.BasicSalary > AppConstants.Payroll.MaxMonthlySalary)
            throw new ArgumentException($"Basic salary must be more than 0 and at most RM {AppConstants.Payroll.MaxMonthlySalary:N0}.");
        if (decimal.Round(req.BasicSalary, 2) != req.BasicSalary)
            throw new ArgumentException("Basic salary cannot have more than two decimal places.");
        if (!string.Equals(req.PayFrequency, AppConstants.Payroll.Monthly, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only monthly pay is supported.");

        var bankName    = Clean(req.BankName, 100, "Bank name");
        var bankAccount = Clean(req.BankAccount, 34, "Bank account");
        var bankHolder  = Clean(req.BankHolder, 100, "Account holder");

        // One Serializable transaction, like a pay item: a run submitted while the row is being added would otherwise freeze
        // without it. The check is what keeps the bank file honest: it pays the account on the latest row on or before the
        // month's last day, read when the file is taken, so a row dated inside a month that is already past draft could change
        // the payee after the approver looked (the approver never sees account numbers).
        return await SerializableWork.RunAsync(db, async c =>
        {
            await PayrollRunWork.RequirePreparerAsync(db, req.By, c);
            if (!await db.Staff.AnyAsync(s => s.Id == req.EmployeeId, c))
                throw new KeyNotFoundException($"Staff {req.EmployeeId} not found.");
            if (await db.SalaryProfiles.AnyAsync(p => p.EmployeeId == req.EmployeeId && p.EffectiveFrom == req.EffectiveFrom, c))
                throw new InvalidOperationException(
                    $"A salary effective {req.EffectiveFrom:yyyy-MM-dd} already exists. History is never rewritten: add a later effective date instead.");
            var frozen = await PayItemUse.FrozenMonthsAsync(db, req.EmployeeId, c);
            if (frozen.Count > 0 && req.EffectiveFrom.Year * 12 + req.EffectiveFrom.Month <= frozen.Max())
                throw new InvalidOperationException(
                    "A payroll run that is already submitted, approved or locked covers that month for this person, so a salary cannot start then. Start it from the next month, or return or reopen the run first.");

            var profile = SalaryProfile.Create(req.EmployeeId, req.EffectiveFrom, req.BasicSalary,
                AppConstants.Payroll.Monthly, bankName, bankAccount, bankHolder, createdBy: currentUser.UserName);
            db.SalaryProfiles.Add(profile);
            // No catch for the unique (employee, effective date) index on purpose: in a Serializable transaction a concurrent
            // request adding the same date, or a run submitted meanwhile, surfaces as a serialization failure that the retry
            // strategy runs again, and the retry's own checks above then give the true answer (already exists, or frozen).
            // Turning every DbUpdateException into "already exists" would hide those and mislead the user.
            await db.SaveChangesAsync(c);

            // The audit row records THAT a salary changed and from when, never the amounts or the account.
            await audit.LogAsync("SalaryProfile", profile.Id.ToString(), "Created", null, "Admin",
                $"Effective {req.EffectiveFrom:yyyy-MM-dd}", c);
            return profile.Id;
        }, ct);
    }

    private static string? Clean(string? value, int max, string label)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        if (v.Length > max) throw new ArgumentException($"{label} cannot exceed {max} characters.");
        return v;
    }
}
