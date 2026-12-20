namespace DangerouslyOffline.Core;

// Gives every account that has none yet the number the game knows it by. A number is an identity: one that an
// account holds is never touched, and no two accounts may hold the same one.
internal static class NativeIdentityAllocator
{
    internal static void Ensure(DatabaseState state)
    {
        var held = new HashSet<uint>();
        var waiting = new List<AccountState>();
        foreach (var account in state.Accounts.Values)
        {
            if (account.NativeUserId == 0) waiting.Add(account);
            else if (!held.Add(account.NativeUserId)) throw new InvalidDataException("Duplicate private native user identity.");
        }
        if (waiting.Count == 0) return;

        // Served by account id, so the outcome never depends on how the table happens to be ordered.
        waiting.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
        ulong candidate = 1;
        foreach (var account in waiting)
        {
            while (candidate <= uint.MaxValue && held.Contains((uint)candidate)) candidate++;
            if (candidate > uint.MaxValue) throw new InvalidDataException("Private native identity space is exhausted.");
            account.NativeUserId = (uint)candidate;
            held.Add((uint)candidate);
        }
    }
}
