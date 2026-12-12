namespace Shop;

public interface IWallet
{
    bool TrySpend(long amount);
}

/// <summary>The player's money.</summary>
public sealed class Economy : IWallet
{
    public long Money;
    public long Spent { get; private set; }

    public bool TrySpend(long amount)
    {
        if (Money < amount) return false;
        Money -= amount;
        Spent += amount;
        return true;
    }

    public bool TrySpend(int line, long amount) => TrySpend(amount);

    public bool Affords(long amount) => Money >= amount;
}
