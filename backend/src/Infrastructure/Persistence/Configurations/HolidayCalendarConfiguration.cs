using HRNexus.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HRNexus.Infrastructure.Persistence.Configurations;

public class HolidayCalendarConfiguration : IEntityTypeConfiguration<HolidayCalendar>
{
    public void Configure(EntityTypeBuilder<HolidayCalendar> b)
    {
        b.HasKey(c => c.Year);
        b.Property(c => c.Year).ValueGeneratedNever();
        b.Property(c => c.UpdatedAt).HasColumnType("timestamp with time zone");
        b.Property(c => c.UpdatedBy).HasMaxLength(100);
        b.HasMany(c => c.Holidays).WithOne().HasForeignKey(h => h.Year).OnDelete(DeleteBehavior.Cascade);
        b.Navigation(c => c.Holidays).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

public class PublicHolidayConfiguration : IEntityTypeConfiguration<PublicHoliday>
{
    public void Configure(EntityTypeBuilder<PublicHoliday> b)
    {
        b.ToTable("PublicHolidays");
        // A date is a holiday once; the year is the calendar it belongs to.
        b.HasKey(h => new { h.Year, h.Date });
        b.Property(h => h.Year).ValueGeneratedNever();
        b.Property(h => h.Name).HasMaxLength(HolidayCalendar.MaxNameLength).IsRequired();
    }
}
