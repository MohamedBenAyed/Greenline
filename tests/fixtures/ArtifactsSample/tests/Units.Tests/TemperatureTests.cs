namespace Units.Tests;

public class TemperatureTests
{
    [Fact]
    public void Boiling_point() => Assert.Equal(212, Temperature.ToFahrenheit(100));
}
