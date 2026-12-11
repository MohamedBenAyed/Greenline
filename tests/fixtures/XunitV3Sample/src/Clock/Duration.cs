namespace Clock;

public static class Duration
{
    public static string Format(int seconds)
    {
        return $"{seconds / 60}:{seconds % 60:00}"; // @format
    }
}
