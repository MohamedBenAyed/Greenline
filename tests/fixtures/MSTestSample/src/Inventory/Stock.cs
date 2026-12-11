namespace Inventory;

public static class Stock
{
    public static int Remove(int quantity, int removed)
    {
        if (removed > quantity)
        {
            throw new InvalidOperationException("Not enough stock"); // @not-enough
        }

        return quantity - removed; // @remove
    }

    public static bool IsLow(int quantity)
    {
        return quantity < 5; // @is-low
    }
}
