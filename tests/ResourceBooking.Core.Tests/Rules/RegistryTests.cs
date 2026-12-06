using ResourceBooking.Core.Rules;

namespace ResourceBooking.Core.Tests.Rules;

public class RegistryTests
{
    private static BookingRuleRegistry Registry() => new([new UserLimitRule(), new OverlapRule()]);

    [Theory]
    [InlineData("overlap", typeof(OverlapRule))]
    [InlineData("user_limit", typeof(UserLimitRule))]
    public void test_lookup_with_known_code_returns_tool(string code, Type expected)
    {
        var rule = Registry().Get(code);

        Assert.IsType(expected, rule);
        Assert.Equal(code, rule.Code);
    }

    [Theory]
    [InlineData("send_sms")]
    [InlineData("OVERLAP")]
    [InlineData("")]
    public void test_lookup_with_unknown_code_throws(string code)
    {
        var error = Assert.Throws<UnknownOperationException>(() => Registry().Get(code));

        Assert.Equal("unknown_operation", error.Code);
        Assert.Equal(code, error.Operation);
    }

    [Fact]
    public void test_rules_when_registered_backwards_follow_order()
    {
        Assert.Equal(new[] { "overlap", "user_limit" }, Registry().GetRules().Select(r => r.Code));
    }

    [Fact]
    public void test_registry_without_rules_throws()
    {
        Assert.Throws<InvalidOperationException>(() => new BookingRuleRegistry([]));
    }

    [Fact]
    public void test_registry_with_duplicate_codes_throws()
    {
        Assert.Throws<InvalidOperationException>(() => new BookingRuleRegistry([new OverlapRule(), new OverlapRule()]));
    }
}
