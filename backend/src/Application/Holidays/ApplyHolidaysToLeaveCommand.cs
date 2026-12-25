using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Leave;
using HRNexus.Application.Policy;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using MediatR;

namespace HRNexus.Application.Holidays;

/// <summary>
/// Gives each leave the hours it costs by today's holiday calendar. The hours are the ones the person saw; if any has
/// moved since, nothing is changed. Returns how many were updated.
/// </summary>
public record ApplyHolidaysToLeaveCommand(IReadOnlyList<HolidayHours> Items, Guid? ActingUserId = null) : IRequest<int>
{
    /// <summary>The most leave one request may change (the bulk limit).</summary>
    public const int MaxItems = 100;
}

/// <param name="Id">The leave.</param>
/// <param name="Hours">The new hours that were shown for it.</param>
public record HolidayHours(Guid Id, decimal Hours);

public class ApplyHolidaysToLeaveCommandHandler(
    IAppDbContext db, INotificationHub notifHub, IPushNotificationService pushSvc, IAuditService audit)
    : IRequestHandler<ApplyHolidaysToLeaveCommand, int>
{
    public async Task<int> Handle(ApplyHolidaysToLeaveCommand req, CancellationToken ct)
    {
        if (req.Items.Count is 0 or > ApplyHolidaysToLeaveCommand.MaxItems)
            throw new ArgumentException($"Send between 1 and {ApplyHolidaysToLeaveCommand.MaxItems} leave requests.");
        var shown = req.Items.DistinctBy(i => i.Id).ToDictionary(i => i.Id, i => i.Hours);
        if (shown.Count != req.Items.Count) throw new ArgumentException("Send each leave request once.");

        // Serializable: a calendar saved, or a leave edited, while this runs must not slip in between the check and the change.
        var notices = await SerializableWork.RunAsync(db, async c =>
        {
            var company = (await CompanyPolicyReader.GetAsync(db, c)).Schedule;
            var catalog = await LeaveCatalogReader.GetAsync(db, c);
            var ids = shown.Keys.ToList();
            var found = await LeaveHolidayDifferences.FindAsync(db, catalog, company, db.LeaveRequests.Where(l => ids.Contains(l.Id)), c);

            if (found.Any(d => d.Leave.EmployeeId == req.ActingUserId))
                throw new InvalidOperationException("You cannot change the hours of your own leave. Ask another administrator.");
            if (found.Count != shown.Count || found.Any(d => d.NewHours != shown[d.Leave.Id]))
                throw new InvalidOperationException("The holidays or the leave changed since this list was loaded. Check the new figures and try again.");

            var sent = new List<Notification>();
            var trail = new List<(Guid Id, string Change)>();
            foreach (var d in found)
            {
                var before = d.Leave.Hours!.Value;
                d.Leave.ApplyHolidays(d.NewHours, d.Basis, d.Holidays);
                trail.Add((d.Leave.Id, $"Hours {before:0.##} → {d.NewHours:0.##}"));
                if (before == d.NewHours) continue;   // the holiday moved to another day of the leave: nothing changes for the person
                var notice = Notification.Create(d.Leave.EmployeeId, "Leave Hours Updated",
                    $"Your {catalog.Phrase(d.Leave.LeaveType)} ({d.Leave.StartDate:MMM d} – {d.Leave.EndDate:MMM d}) now costs {d.NewHours:0.##}h " +
                    $"instead of {before:0.##}h, because the public holidays changed.",
                    AppConstants.NotificationType.LeaveUpdated, d.Leave.Id.ToString());
                db.Notifications.Add(notice);
                sent.Add(notice);
            }
            await db.SaveChangesAsync(c);
            foreach (var (id, change) in trail)
                await audit.LogAsync("LeaveRequest", id.ToString(), "HolidaysApplied", null, "Admin", change, c);
            return sent;
        }, ct);

        // Best effort, after the commit: the saved notification already tells the person.
        foreach (var n in notices)
        {
            try
            {
                await notifHub.SendToUserAsync(n.EmployeeId, new NotificationPayload(n.Id.ToString(), n.Title, n.Message,
                    n.Type, n.RelatedId, n.CreatedAt.ToString("yyyy-MM-dd HH:mm")), ct);
            }
            catch { /* the bell shows it on the next load */ }

            try { await pushSvc.SendAsync(n.EmployeeId, n.Title, n.Message, "/my-leave", ct); }
            catch { /* best effort */ }
        }
        return req.Items.Count;
    }
}
