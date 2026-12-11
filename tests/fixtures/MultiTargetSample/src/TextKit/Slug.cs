namespace TextKit;

public static class Slug
{
    public static string From(string title)
    {
        return title.Trim().ToLowerInvariant().Replace(' ', '-'); // @slug
    }
}
