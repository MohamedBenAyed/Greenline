namespace Billing.Tests;

public class InvoiceTests
{
    [Fact]
    public void Adds_tax() => Assert.Equal(120m, Invoice.Total(100m, 0.2m));
}
