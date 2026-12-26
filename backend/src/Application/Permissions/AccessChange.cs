namespace HRNexus.Application.Permissions;

/// <summary>How a change of access is written in the audit log: "+payroll.view -staff.manage".</summary>
internal static class AccessChange
{
    public static string Describe(IEnumerable<string> added, IEnumerable<string> removed) =>
        string.Join(" ", added.Order(StringComparer.Ordinal).Select(a => "+" + a).Concat(removed.Order(StringComparer.Ordinal).Select(r => "-" + r)));
}
