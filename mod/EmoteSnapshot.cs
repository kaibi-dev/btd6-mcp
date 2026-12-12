namespace BloonsAgent;

internal static class EmoteSnapshot
{
    // Never enumerate the game's mutable IL2CPP lists, including on a retry.
    public static List<T> Read<T>(Func<int> count, Func<int, T> at)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int size = count();
            var values = new List<T>(size);
            try
            {
                for (int i = 0; i < size; i++) values.Add(at(i));
                if (count() == size) return values;
            }
            catch (Exception) when (count() != size) { }
        }
        throw new InvalidOperationException("Emote catalog is refreshing. Retry after it settles.");
    }
}
