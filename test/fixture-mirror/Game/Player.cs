namespace Game
{
    public sealed class Player
    {
        public int Go() => Lib.Bus.Submit(new[] { 1, 2, 3 });

        public int Size(Lib.Road r) => r.Size;

        public int Cash(Lib.Money m) => m.Size;
    }
}
