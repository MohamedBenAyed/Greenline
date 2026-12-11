using Microsoft.AspNetCore.Mvc.Testing;

namespace Greetings.Api.Tests;

public class HelloEndpointTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Says_hello()
    {
        var client = factory.CreateClient();
        Assert.Equal("Hello Ada", await client.GetStringAsync("/hello/Ada"));
    }
}
