using Jogeoai.Domain;

namespace Jogeoai.Tests;

public sealed class CloroAvailabilityRulesTests
{
    [Theory]
    [InlineData(0, 0, 0, 0, null)]
    [InlineData(6, 1, 0, 0, null)]
    [InlineData(6, 0, 1, 0, null)]
    [InlineData(6, 0, 0, 0, CloroAvailabilityRules.KeysExhausted)]
    [InlineData(6, 0, 0, 2, CloroAvailabilityRules.KeysExhausted)]
    [InlineData(2, 0, 0, 2, CloroAvailabilityRules.KeysInvalid)]
    public void KeyPoolReason_IsSetOnlyWhenNoKeyIsSelectableOrCooling(int enabled, int available, int cooling, int invalid, string? code)
        => Assert.Equal(code, CloroAvailabilityRules.KeyPoolReason(enabled, available, cooling, invalid)?.Code);

    [Fact]
    public void CatalogReason_ChecksSettingsBeforeTheKeyPool()
    {
        var exhausted = CloroAvailabilityRules.KeyPoolReason(6, 0, 0, 0);
        Assert.Equal(CloroAvailabilityRules.Disabled, CloroAvailabilityRules.CatalogReason(false, true, 6, exhausted)?.Code);
        Assert.Equal(CloroAvailabilityRules.NotConfigured, CloroAvailabilityRules.CatalogReason(true, false, 6, exhausted)?.Code);
        Assert.Equal(CloroAvailabilityRules.NotConfigured, CloroAvailabilityRules.CatalogReason(true, true, 0, null)?.Code);
        var reason = CloroAvailabilityRules.CatalogReason(true, true, 6, exhausted);
        Assert.Equal(CloroAvailabilityRules.KeysExhausted, reason?.Code);
        Assert.Equal("国外模型的采集额度已用完", reason?.Message);
        Assert.Null(CloroAvailabilityRules.CatalogReason(true, true, 6, null));
    }
}
