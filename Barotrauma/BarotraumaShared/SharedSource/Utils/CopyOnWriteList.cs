using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Barotrauma
{
    // Writes to a shared list by publishing a modified copy. A published list is never modified.
    // Keep the field a List<T> so code and mods compiled against it still bind.
    internal static class CopyOnWriteList
    {
        public static void Add<T>(ref List<T> field, T item, object writeLock)
        {
            lock (writeLock)
            {
                List<T> current = field;
                var next = new List<T>(current.Count + 1);
                next.AddRange(CollectionsMarshal.AsSpan(current));
                next.Add(item);
                Volatile.Write(ref field, next);
            }
        }

        public static bool Remove<T>(ref List<T> field, T item, object writeLock)
        {
            lock (writeLock)
            {
                List<T> current = field;
                int index = current.IndexOf(item);
                if (index < 0) { return false; }
                var span = CollectionsMarshal.AsSpan(current);
                var next = new List<T>(current.Count - 1);
                next.AddRange(span[..index]);
                next.AddRange(span[(index + 1)..]);
                Volatile.Write(ref field, next);
                return true;
            }
        }

        public static void Clear<T>(ref List<T> field, object writeLock)
        {
            lock (writeLock)
            {
                Volatile.Write(ref field, new List<T>());
            }
        }
    }
}
