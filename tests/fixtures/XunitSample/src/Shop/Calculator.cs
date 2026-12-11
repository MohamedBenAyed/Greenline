namespace Shop;

// "// @name" markers identify lines that the end-to-end tests check.
public static class Calculator
{
    public static int Add(int a, int b)
    {
        return a + b; // @add
    }

    public static int Divide(int a, int b)
    {
        if (b == 0)
        {
            throw new DivideByZeroException(); // @divide-by-zero
        }

        return a / b; // @divide
    }

    public static async Task<int> AddLaterAsync(int a, int b)
    {
        await Task.Yield();
        return a + b; // @add-async
    }

    public static int Square(int x)
    {
        return x * x; // @square
    }

    public static int NeverCalled(int x)
    {
        return x - 1; // @never-called
    }
}
