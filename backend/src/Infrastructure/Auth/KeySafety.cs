namespace HRNexus.Infrastructure.Auth;

/// <summary>
/// Refuses signing and encryption keys that are not secret. With a public signing key anyone can write themselves an
/// administrator's token; with a public encryption key the encrypted personal and pay data can be read from a copy of the database.
/// </summary>
public static class KeySafety
{
    public const int MinLength = 32;

    /// <summary>What every default or placeholder key in this repository contains, in old versions too (compose, appsettings, .env.example).</summary>
    private static readonly string[] PublicMarkers = ["change_in_production", "change_me", "replace-this"];

    /// <summary>True when the key is too short, or a default or placeholder that anyone can read in the repository.</summary>
    public static bool IsUnsafe(string key) =>
        key.Length < MinLength || PublicMarkers.Any(m => key.Contains(m, StringComparison.OrdinalIgnoreCase));
}
