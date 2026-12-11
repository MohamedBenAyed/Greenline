namespace TextKit.Tests;

public class SlugTests
{
    [Fact]
    public void Lowercases_and_joins_words() => Assert.Equal("hello-world", Slug.From(" Hello World "));
}
