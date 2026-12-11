using NUnit.Framework;

namespace Geometry.Tests;

[TestFixture]
public class ShapesTests
{
    [TestCase(2, 4)]
    [TestCase(3, 9)]
    public void SquareArea_is_side_squared(int side, int expected) => Assert.That(Shapes.SquareArea(side), Is.EqualTo(expected));

    [Test]
    public async Task Perimeter_is_four_sides() => Assert.That(await Shapes.PerimeterAsync(5), Is.EqualTo(20));
}
