namespace Calculator;

public static class PriceCalculator
{
    public static decimal Total(decimal unitPrice, int quantity)
    {
        if (quantity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity));
        }

        var total = unitPrice * quantity;
        if (quantity >= 10)
        {
            total *= 0.9m; // 10% bulk discount
        }

        return total;
    }

    public static decimal WithVat(decimal amount, decimal rate = 0.20m)
    {
        // Not covered by any test yet: this line shows a grey marker.
        return Math.Round(amount * (1 + rate), 2);
    }
}
