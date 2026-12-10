using Calculator;

namespace Calculator.Tests;

public class PriceCalculatorTests
{
    [Fact]
    public void Total_multiplies_price_by_quantity()
    {
        Assert.Equal(30m, PriceCalculator.Total(10m, 3));
    }

    [Fact]
    public void Total_applies_bulk_discount_from_ten_items()
    {
        Assert.Equal(90m, PriceCalculator.Total(10m, 10));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-5)]
    public void Total_rejects_negative_quantity(int quantity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PriceCalculator.Total(10m, quantity));
    }

    // Try it: uncomment, save, and watch the markers turn red.
    // [Fact]
    // public void WithVat_adds_twenty_percent()
    // {
    //     Assert.Equal(121m, PriceCalculator.WithVat(100m));
    // }
}
