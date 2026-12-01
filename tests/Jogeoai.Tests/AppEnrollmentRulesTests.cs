using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

public sealed class AppEnrollmentRulesTests
{
    [Fact]
    public void GeneratedCodesHaveFifteenIndependentBase32SymbolsAndRoundTripInThreeGroups()
    {
        Assert.Equal(32, AppEnrollmentRules.Alphabet.Distinct().Count());
        for (var i = 0; i < 20; i++)
        {
            var raw = AppEnrollmentRules.NewCode();
            Assert.Equal(15, raw.Length);
            Assert.All(raw, c => Assert.Contains(c, AppEnrollmentRules.Alphabet));
            var display = AppEnrollmentRules.Format(raw);
            Assert.All(display.Split('-'), group => Assert.Equal(5, group.Length));
            Assert.Equal(raw, AppEnrollmentRules.Normalize(display.ToLowerInvariant()));
        }
        Assert.Matches("^[a-f0-9]{64}$", AppCollectorPoolStore.HashToken("0123456789ABCDE"));
    }

    [Theory]
    [InlineData("  oIl34-56\t789-aBcDe", "0113456789ABCDE")]
    [InlineData("0123456789ABCDU", null)]
    [InlineData("0123456789ABCDE0", null)]
    [InlineData("0123456789ABCD", null)]
    [InlineData("0123456789ABCDı", null)]
    [InlineData(null, null)]
    public void InputNormalizationAcceptsOnlySupportedCharacters(string? value, string? normalized)
        => Assert.Equal(normalized, AppEnrollmentRules.Normalize(value));

    [Fact]
    public void TtlNameAndInstallationIdMatchTheContract()
    {
        Assert.Equal([10, 30, 120, 1440], Enumerable.Range(0, 1441).Where(AppEnrollmentRules.TtlValid));
        Assert.False(AppEnrollmentRules.NameValid("  "));
        Assert.True(AppEnrollmentRules.NameValid(new string('字', 64)));
        Assert.False(AppEnrollmentRules.NameValid(new string('字', 65)));
        Assert.True(AppEnrollmentRules.InstallationIdValid("aB12-aB12_aB1234"));
        Assert.False(AppEnrollmentRules.InstallationIdValid(new string('é', 16)));
        Assert.False(AppEnrollmentRules.InstallationIdValid(new string('x', 15)));
        Assert.True(AppEnrollmentRules.InstallationIdValid(new string('x', 64)));
        Assert.False(AppEnrollmentRules.InstallationIdValid(new string('x', 65)));
    }
}
