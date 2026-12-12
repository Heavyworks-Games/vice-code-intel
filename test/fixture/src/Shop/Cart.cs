namespace Shop;

public class Cart
{
    readonly IWallet wallet;

    public Cart(IWallet wallet)
    {
        this.wallet = wallet;
    }

    public int Items;

    public bool Buy(long price)
    {
        if (!wallet.TrySpend(price)) return false;
        Items++;
        return true;
    }
}

public static class Store
{
    public static Cart Open(Economy e) => new Cart(e);

    public static long Report(Economy e) => e.Money + e.Spent;
}
