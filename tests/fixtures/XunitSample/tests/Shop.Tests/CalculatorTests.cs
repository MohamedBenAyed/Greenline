namespace Shop.Tests;

public class CalculatorTests
{
    [Fact]
    public void Add_returns_the_sum() => Assert.Equal(5, Calculator.Add(2, 3));

    [Theory]
    [InlineData(6, 3, 2)]
    [InlineData(9, 3, 3)]
    public void Divide_returns_the_quotient(int a, int b, int expected) => Assert.Equal(expected, Calculator.Divide(a, b));

    [Fact]
    public async Task AddLaterAsync_returns_the_sum() => Assert.Equal(7, await Calculator.AddLaterAsync(3, 4));

    [Fact]
    public void Square_fails_on_purpose() => Assert.Equal(10, Calculator.Square(3));

    public class Nested
    {
        [Fact]
        public void Divide_by_zero_throws() => Assert.Throws<DivideByZeroException>(() => Calculator.Divide(1, 0));
    }
}
