using Ledger.Domain.Values;

namespace Ledger.Domain.Tests.Values;

public class MoneyTests
{
    private static readonly Currency Usd = new("USD", 2);
    private static readonly Currency Jpy = new("JPY", 0);

    [Fact]
    public void Equal_amounts_are_equal_values()
    {
        Assert.Equal(new Money(5000, Usd), new Money(5000, new Currency("USD", 2)));
    }

    [Fact]
    public void Adds_and_subtracts_in_minor_units()
    {
        var total = new Money(5000, Usd) + new Money(250, Usd) - new Money(50, Usd);

        Assert.Equal(5200, total.Minor);
    }

    [Fact]
    public void Refuses_to_mix_currencies()
    {
        Assert.Throws<InvalidOperationException>(() => new Money(100, Usd) + new Money(100, Jpy));
    }

    [Fact]
    public void Throws_on_overflow_instead_of_wrapping()
    {
        var max = new Money(long.MaxValue, Usd);

        Assert.Throws<OverflowException>(() => max + new Money(1, Usd));
    }

    [Theory]
    [InlineData(MidpointRounding.ToEven, 12)]
    [InlineData(MidpointRounding.AwayFromZero, 13)]
    public void Rounds_calculated_amounts_with_the_given_rule(MidpointRounding rounding, long expectedMinor)
    {
        var fee = Money.FromDecimal(0.125m, Usd, rounding);

        Assert.Equal(expectedMinor, fee.Minor);
    }

    [Fact]
    public void Decimal_scale_does_not_change_the_stored_amount()
    {
        var a = Money.FromDecimal(50m, Usd, MidpointRounding.ToEven);
        var b = Money.FromDecimal(50.000m, Usd, MidpointRounding.ToEven);

        Assert.Equal(a, b);
        Assert.Equal(5000, b.Minor);
    }

    [Theory]
    [InlineData(5000, "USD", 2, "50.00 USD")]
    [InlineData(500, "JPY", 0, "500 JPY")]
    [InlineData(-1234, "KWD", 3, "-1.234 KWD")]
    public void Formats_for_display(long minor, string code, int minorUnits, string expected)
    {
        Assert.Equal(expected, new Money(minor, new Currency(code, minorUnits)).ToString());
    }

    [Theory]
    [InlineData("usd", 2)]
    [InlineData("US", 2)]
    [InlineData("USD", 5)]
    public void Rejects_invalid_currencies(string code, int minorUnits)
    {
        Assert.ThrowsAny<ArgumentException>(() => new Currency(code, minorUnits));
    }
}
