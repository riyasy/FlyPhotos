#nullable enable
using System;
using System.Collections.Generic;

namespace FlyPhotos.Display.State;

/// <summary>
/// Publishes the key snapshot and navigation position together, so readers always see a position in the same list.
/// </summary>
internal sealed record NavState(IReadOnlyList<int> Keys, int Position)
{
    /// <summary>Before the list is known (the first photo is loading): nothing to navigate.</summary>
    public static readonly NavState None = new(Array.Empty<int>(), -1);

    /// <summary>The key at <see cref="Position"/>, or -1 for <see cref="None"/>.</summary>
    public int Key => Position >= 0 ? Keys[Position] : -1;

    /// <summary>Finds <paramref name="key"/>, or returns -1. Starts at <see cref="Position"/> because display can lag navigation.</summary>
    public int FindKeyPosition(int key)
    {
        if (key < 0) return -1;
        int start = Math.Max(Position, 0);
        for (int d = 0; d < Keys.Count; d++)
        {
            if (start - d >= 0 && Keys[start - d] == key) return start - d;
            if (d > 0 && start + d < Keys.Count && Keys[start + d] == key) return start + d;
        }
        return -1;
    }
}
