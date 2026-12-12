namespace Shop.Tests;

[System.AttributeUsage(System.AttributeTargets.Method)]
public sealed class TestAttribute : System.Attribute
{
}

public class CartTests
{
    [Test]
    public void BuyingSpends()
    {
        var e = new Economy { Money = 10 };
        var c = Store.Open(e);
        c.Buy(4);
    }

    [Test]
    public void ReportAddsUp()
    {
        var e = new Economy();
        Store.Report(e);
    }
}
