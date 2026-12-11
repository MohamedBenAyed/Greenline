namespace Shop.Tests;

public class FormatterTests
{
    [Fact]
    public void Price_has_two_decimals() => Assert.Equal("4.50 EUR", Formatter.Price(4.5m));
}
