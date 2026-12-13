using System;
using System.Threading.Tasks;

namespace Noname.AvatarTools.Editor
{
    // Each range owns disjoint output. Only managed arrays and value types are
    // touched by workers. Merge in range order to keep the solver deterministic.
    internal static class SurfaceWork
    {
        internal static int Count(int size) => size < 1024 ? 1
                                                           : Math.Min((size + 511) / 512,
                                                                      Math.Min(Environment.ProcessorCount, 16) * 2);

        internal static void For(int size, Action<int, int, int> work)
        {
            int count = Count(size);
            if (count == 1)
            {
                work(0, 0, size);
                return;
            }
            Parallel.For(0, count, i => work(i, (int)((long)size * i / count), (int)((long)size * (i + 1) / count)));
        }
    }
}
