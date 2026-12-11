namespace Billing;

public static class Invoice
{
    public static decimal Total(decimal amount, decimal taxRate)
    {
        return Math.Round(amount * (1 + taxRate), 2); // @total
    }
}
