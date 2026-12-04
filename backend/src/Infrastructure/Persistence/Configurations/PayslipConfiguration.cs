using HRNexus.Application.Common.Interfaces;
using HRNexus.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HRNexus.Infrastructure.Persistence.Configurations;

/// <summary>
/// The issued payslip PDF is pay data (net, EPF, tax), so its bytes are encrypted at rest like every other figure; a
/// database dump or backup shows only ciphertext. Nothing queries inside it. It goes with its run (a run that can be
/// deleted is a draft, which has none), and a person with a payslip cannot be removed: a payroll record is kept for the
/// retention period.
/// </summary>
public class PayslipConfiguration(IFieldEncryptor encryptor) : IEntityTypeConfiguration<Payslip>
{
    public void Configure(EntityTypeBuilder<Payslip> b)
    {
        var enc = new EncryptedColumns(encryptor);
        b.ToTable("Payslips");
        b.HasKey(p => p.Id);
        b.Property(p => p.Id).ValueGeneratedNever();
        b.Property(p => p.Number).HasMaxLength(40).IsRequired();
        b.Property(p => p.Content).HasConversion(enc.Text).HasColumnType("text").IsRequired();
        b.Property(p => p.IssuedAt).HasColumnType("timestamp with time zone");
        b.HasOne<PayrollRun>().WithMany().HasForeignKey(p => p.RunId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Staff>().WithMany().HasForeignKey(p => p.EmployeeId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(p => new { p.RunId, p.EmployeeId }).IsUnique();
        b.HasIndex(p => p.EmployeeId);
        b.HasIndex(p => new { p.Year, p.Month });
    }
}
