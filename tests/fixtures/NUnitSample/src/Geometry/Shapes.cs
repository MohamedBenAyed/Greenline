namespace Geometry;

public static class Shapes
{
    public static int SquareArea(int side)
    {
        return side * side; // @square-area
    }

    public static async Task<int> PerimeterAsync(int side)
    {
        await Task.Delay(1);
        return side * 4; // @perimeter
    }

    public static int Unused()
    {
        return 42; // @unused
    }
}
