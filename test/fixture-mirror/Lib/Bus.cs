using System;

namespace Lib
{
    public static class Bus
    {
        public static int Submit(ReadOnlySpan<int> items) => items.Length;
    }
}
