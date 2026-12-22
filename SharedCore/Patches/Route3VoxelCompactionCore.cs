using System;

namespace Revale.Core.Layer2
{
    internal readonly struct VoxelDictionaryLayout
    {
        internal readonly int OccupiedSpan, LiveCount, EntrySlots, BucketSlots, EntryBytes, BucketBytes;

        public VoxelDictionaryLayout(int occupiedSpan, int liveCount, int entrySlots, int bucketSlots, int entryBytes, int bucketBytes)
        {
            OccupiedSpan = occupiedSpan;
            LiveCount = liveCount;
            EntrySlots = entrySlots;
            BucketSlots = bucketSlots;
            EntryBytes = entryBytes;
            BucketBytes = bucketBytes;
        }

        internal long AllocatedBytes => (long)EntryBytes + BucketBytes;
        internal int EntryStride => EntrySlots > 0 ? EntryBytes / EntrySlots : 0;
        internal bool IsAllocatedLayoutValid => LiveCount >= 0 && OccupiedSpan >= LiveCount &&
            EntrySlots > 0 && OccupiedSpan <= EntrySlots && BucketSlots > 0 &&
            EntryStride > 0 && EntryBytes % EntrySlots == 0 && BucketBytes == (long)BucketSlots * sizeof(int);
    }

    internal static class Route3VoxelCompactionCore
    {
        internal const int MinimumSavingsBytes = 64;

        // The complete SE 1.211 HashHelpers table. Refuse out-of-table sizes rather than risk
        // integer overflow in Keen's native allocator; valid micro-leaves are far below this cap.
        private static readonly int[] Primes = {
            3, 7, 11, 17, 23, 29, 37, 47, 59, 71, 89, 107, 131, 163, 197, 239, 293,
            353, 431, 521, 631, 761, 919, 1103, 1327, 1597, 1931, 2333, 2801, 3371,
            4049, 4861, 5839, 7013, 8419, 10103, 12143, 14591, 17519, 21023, 25229,
            30293, 36353, 43627, 52361, 62851, 75431, 90523, 108631, 130363, 156437,
            187751, 225307, 270371, 324449, 389357, 467237, 560689, 672827, 807403,
            968897, 1162687, 1395263, 1674319, 2009191, 2411033, 2893249, 3471899,
            4166287, 4999559, 5999471, 7199369
        };

        internal static long WasteBytes(VoxelDictionaryLayout layout)
        {
            // Baseline is ideal capacity for live entries alone. Holes and growth headroom
            // count as waste here, but are not necessarily reclaimable by Resize.
            int prime = PrimeAtLeast(layout.LiveCount);
            return prime == 0 || !layout.IsAllocatedLayoutValid ? 0 :
                Math.Max(0, layout.AllocatedBytes - BytesAtCapacity(layout, prime));
        }

        internal static int ChooseTarget(VoxelDictionaryLayout layout)
        {
            if (!layout.IsAllocatedLayoutValid)
                return 0;

            // Resize copies [0, count), including removed slots, and preserves the free list.
            int span = Math.Max(layout.OccupiedSpan, layout.LiveCount);
            int target = PrimeAtLeast((long)span + Math.Max(1, span / 16));
            if (target == 0 || target > layout.EntrySlots ||
                (long)target * layout.EntryStride > int.MaxValue)
                return 0;

            long saved = layout.AllocatedBytes - BytesAtCapacity(layout, target);
            bool oversizedInitialBuckets = layout.BucketSlots == 4L * layout.EntrySlots;
            return saved >= MinimumSavingsBytes || (oversizedInitialBuckets && saved > 0) ? target : 0;
        }

        private static long BytesAtCapacity(VoxelDictionaryLayout layout, int capacity)
        {
            return capacity * ((long)layout.EntryStride + sizeof(int));
        }

        private static int PrimeAtLeast(long minimum)
        {
            if (minimum < 0 || minimum > Primes[Primes.Length - 1])
                return 0;
            int index = Array.BinarySearch(Primes, (int)minimum);
            return Primes[index >= 0 ? index : ~index];
        }
    }
}
