namespace Weather.Tests;

[TestClass]
public class ForecastTests
{
    [TestMethod]
    public void Hot_from_25_degrees() => Assert.AreEqual("hot", Forecast.Describe(30));

    [TestMethod]
    public void Mild_below_25_degrees() => Assert.AreEqual("mild", Forecast.Describe(10));
}
