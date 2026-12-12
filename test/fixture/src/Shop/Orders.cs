namespace Shop;

public enum OrderKind { Buy, Refund }

public readonly struct Order
{
    public readonly OrderKind Kind;
    public readonly long Amount;

    public Order(OrderKind kind, long amount)
    {
        Kind = kind;
        Amount = amount;
    }

    public static Order Buy(long amount) => new Order(OrderKind.Buy, amount);

    public static Order Refund(long amount) => new Order(OrderKind.Refund, amount);
}

public static class Prices
{
    public static long Tax;
}

/// <summary>Takes orders and applies them: a switch picks the handler (like a command queue).</summary>
public sealed class Clerk
{
    public static int Opened;
    readonly Economy economy;

    public Clerk(Economy economy)
    {
        this.economy = economy;
        Opened++;
    }

    public void Handle(Order o)
    {
        switch (o.Kind)
        {
            case OrderKind.Buy:
                ApplyBuy(o.Amount);
                break;
            case OrderKind.Refund:
                ApplyRefund(o.Amount);
                break;
        }
    }

    void ApplyBuy(long amount)
    {
        economy.TrySpend(amount + Prices.Tax);
    }

    void ApplyRefund(long amount)
    {
        _ = economy.Affords(0);
        economy.Money += amount;
    }
}
