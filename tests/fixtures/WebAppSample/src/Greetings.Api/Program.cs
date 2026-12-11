using Greetings.Api;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/hello/{name}", (string name) => Greeter.Greet(name));

app.Run();

// Lets WebApplicationFactory<Program> find the entry point.
public partial class Program
{
}
