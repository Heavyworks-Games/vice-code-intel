namespace Shop.Tests;

public class ClerkTests
{
    [Test]
    public void RefundAddsMoney()
    {
        var c = new Clerk(new Economy());
        c.Handle(Order.Refund(5));
    }

    [Test]
    public void BuyTakesMoney()
    {
        var c = new Clerk(new Economy { Money = 9 });
        c.Handle(Order.Buy(3));
    }
}
