using System.Globalization;

namespace Shop;

public static class Formatter
{
    public static string Price(decimal amount)
    {
        return amount.ToString("0.00", CultureInfo.InvariantCulture) + " EUR"; // @price
    }
}
