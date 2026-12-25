using HRNexus.Application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Common;

/// <summary>
/// Runs a change to a staff row again from the stored row when a sign-in saved the same row first. Every attempt to sign in,
/// also with a wrong password, writes the row, so without this anyone could make a password reset or a deactivation fail.
/// The work must read everything it needs itself: nothing tracked by a failed try is kept.
/// </summary>
public static class StaffRowRetry
{
    private const int MaxTries = 10;

    public static async Task<T> RunAsync<T>(IAppDbContext db, Func<Task<T>> work)
    {
        for (var tries = 0; tries < MaxTries; tries++)
        {
            try { return await work(); }
            catch (DbUpdateConcurrencyException) { db.ClearChangeTracker(); }
        }
        throw new InvalidOperationException("This person's record is being changed by someone else. Please try again.");
    }

    public static Task RunAsync(IAppDbContext db, Func<Task> work) =>
        RunAsync(db, async () =>
        {
            await work();
            return true;
        });
}
