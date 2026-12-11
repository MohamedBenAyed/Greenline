using Xunit.Abstractions;

namespace Greenline.E2E;

/// <summary>First full run on each test framework: results, per-test coverage, uncovered lines.</summary>
public class FrameworkTests(ITestOutputHelper output)
{
    private const string Calculator = "src/Shop/Calculator.cs";
    private const string Formatter = "src/Shop/Formatter.cs";

    private const string Add = "Shop.Tests.CalculatorTests.Add_returns_the_sum";
    private const string Divide = "Shop.Tests.CalculatorTests.Divide_returns_the_quotient";
    private const string AddAsync = "Shop.Tests.CalculatorTests.AddLaterAsync_returns_the_sum";
    private const string SquareFails = "Shop.Tests.CalculatorTests.Square_fails_on_purpose";
    private const string DivideByZero = "Shop.Tests.CalculatorTests+Nested.Divide_by_zero_throws";
    private const string Price = "Shop.Tests.FormatterTests.Price_has_two_decimals";

    [Fact]
    public async Task Xunit_reports_results_and_per_test_coverage()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);

        var state = await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        // Results
        Assert.Equal("passed", state.OutcomeOf(Add));
        Assert.Equal("passed", state.OutcomeOf(Divide));        // [Theory] with 2 cases
        Assert.Equal("passed", state.OutcomeOf(AddAsync));      // async test
        Assert.Equal("passed", state.OutcomeOf(DivideByZero));  // nested class
        Assert.Equal("passed", state.OutcomeOf(Price));
        Assert.Equal("failed", state.OutcomeOf(SquareFails));   // fails on purpose

        // Each line is credited to exactly the tests that run it, even across await and parallel classes.
        Expect.Exactly(state.TestsCovering(Calculator, workspace.LineOf(Calculator, "add")), Add);
        Expect.Exactly(state.TestsCovering(Calculator, workspace.LineOf(Calculator, "divide")), Divide);
        Expect.Exactly(state.TestsCovering(Calculator, workspace.LineOf(Calculator, "divide-by-zero")), DivideByZero);
        Expect.Exactly(state.TestsCovering(Calculator, workspace.LineOf(Calculator, "add-async")), AddAsync);
        Expect.Exactly(state.TestsCovering(Calculator, workspace.LineOf(Calculator, "square")), SquareFails);
        Expect.Exactly(state.TestsCovering(Formatter, workspace.LineOf(Formatter, "price")), Price);

        // Code no test runs is reported as uncovered.
        Assert.True(state.IsUncovered(Calculator, workspace.LineOf(Calculator, "never-called")));

        // Paths point to the user's workspace, never to the internal shadow copy.
        Assert.All(state.CoveragePaths, path => Assert.StartsWith(workspace.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NUnit_reports_results_and_per_test_coverage()
    {
        using var workspace = FixtureWorkspace.Create("NUnitSample");
        using var engine = EngineSession.Start(workspace, output);
        const string shapes = "src/Geometry/Shapes.cs";
        const string area = "Geometry.Tests.ShapesTests.SquareArea_is_side_squared";
        const string perimeter = "Geometry.Tests.ShapesTests.Perimeter_is_four_sides";

        var state = await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        Assert.Equal("passed", state.OutcomeOf(area));       // [TestCase] x2
        Assert.Equal("passed", state.OutcomeOf(perimeter));  // async
        Expect.Exactly(state.TestsCovering(shapes, workspace.LineOf(shapes, "square-area")), area);
        Expect.Exactly(state.TestsCovering(shapes, workspace.LineOf(shapes, "perimeter")), perimeter);
        Assert.True(state.IsUncovered(shapes, workspace.LineOf(shapes, "unused")));
    }

    [Fact]
    public async Task MSTest_reports_results_and_per_test_coverage()
    {
        using var workspace = FixtureWorkspace.Create("MSTestSample");
        using var engine = EngineSession.Start(workspace, output);
        const string stock = "src/Inventory/Stock.cs";
        const string remove = "Inventory.Tests.StockTests.Remove_subtracts";
        const string isLow = "Inventory.Tests.StockTests.IsLow_below_five";

        var state = await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        Assert.Equal("passed", state.OutcomeOf(remove));
        Assert.Equal("passed", state.OutcomeOf(isLow));      // [DataRow] x2
        Expect.Exactly(state.TestsCovering(stock, workspace.LineOf(stock, "remove")), remove);
        Expect.Exactly(state.TestsCovering(stock, workspace.LineOf(stock, "is-low")), isLow);
        Assert.True(state.IsUncovered(stock, workspace.LineOf(stock, "not-enough")));
    }
}
