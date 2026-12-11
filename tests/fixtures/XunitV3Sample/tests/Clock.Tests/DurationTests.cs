namespace Clock.Tests;

public class DurationTests
{
    [Theory]
    [InlineData(75, "1:15")]
    [InlineData(5, "0:05")]
    public void Formats_minutes_and_seconds(int seconds, string expected) => Assert.Equal(expected, Duration.Format(seconds));
}
