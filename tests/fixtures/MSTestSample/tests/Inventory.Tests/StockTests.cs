using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Inventory.Tests;

[TestClass]
public class StockTests
{
    [TestMethod]
    public void Remove_subtracts() => Assert.AreEqual(3, Stock.Remove(5, 2));

    [TestMethod]
    [DataRow(2, true)]
    [DataRow(8, false)]
    public void IsLow_below_five(int quantity, bool expected) => Assert.AreEqual(expected, Stock.IsLow(quantity));
}
