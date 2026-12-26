using System.Text.RegularExpressions;
using HRNexus.Infrastructure.Auth;
using Xunit;

namespace HRNexus.Infrastructure.Tests;

/// <summary>WHY: whoever knows the signing key is an administrator, and this repository is public.</summary>
public class KeySafetyTests
{
    [Theory]
    [InlineData("HRNexus_Dev_Secret_Change_In_Production_Min32Chars")]
    [InlineData("HRNexus_Dev_PII_Key_Change_In_Production_32c")]
    [InlineData("NightclubWorkforce_Dev_Secret_Change_In_Production_Min32Chars")]   // older versions
    [InlineData("CHANGE_ME_TO_A_LONG_RANDOM_SECRET_AT_LEAST_32_CHARS")]
    [InlineData("replace-this-with-a-long-random-string-at-least-32-chars")]
    [InlineData("hrnexus_dev_secret_change_in_production_min32chars")]
    [InlineData("0123456789abcdef0123456789abcde")]   // 31 characters
    public void Public_or_short_keys_are_unsafe(string key) => Assert.True(KeySafety.IsUnsafe(key));

    [Fact]
    public void A_random_key_of_32_characters_is_accepted() => Assert.False(KeySafety.IsUnsafe("q7Lw2ZxP0vTn5RkY8sHd3MfB6jCg1UeA"));

    /// <summary>
    /// WHY: a default added to a tracked file later is public the moment it is pushed. Every key value in the files that configure
    /// the app must be one the app refuses (or empty).
    /// </summary>
    [Fact]
    public void Every_key_written_in_a_tracked_settings_file_is_refused()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "docker-compose.yml"))) root = root.Parent;
        Assert.NotNull(root);

        (string File, string Pattern)[] places =
        [
            ("docker-compose.yml", @"\$\{(?:JWT_SECRET|PII_ENCRYPTION_KEY):-([^}]*)\}"),
            (".env.example", @"(?m)^(?:JWT_SECRET|PII_ENCRYPTION_KEY)='?([^'\r\n]*)"),
            ("backend/src/Api/appsettings.json", "\"Key\":\\s*\"([^\"]*)\""),
        ];
        foreach (var (file, pattern) in places)
        {
            var keys = Regex.Matches(File.ReadAllText(Path.Combine(root.FullName, file)), pattern).Select(m => m.Groups[1].Value).ToList();
            Assert.Equal(2, keys.Count);   // the signing key and the encryption key: finding fewer means this test stopped looking
            Assert.All(keys.Where(k => k.Length > 0), k => Assert.True(KeySafety.IsUnsafe(k), $"{file} contains a key the app would accept"));
        }
    }
}
