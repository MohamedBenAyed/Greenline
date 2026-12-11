namespace Weather;

public static class Forecast
{
    public static string Describe(int celsius)
    {
        if (celsius >= 25)
        {
            return "hot"; // @hot
        }

        return "mild"; // @mild
    }
}
