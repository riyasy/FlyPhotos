#nullable enable
using System;
using System.Collections.Generic;
using FlyPhotos.Core.Model;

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

    /// <summary>Finds the photo by identity, or returns -1. Starts at <see cref="Position"/> because display can lag navigation.</summary>
    public int FindPhotoPosition(Photo? photo, Func<int, Photo?> getPhoto)
    {
        if (photo == null) return -1;
        int start = Math.Max(Position, 0);
        for (int d = 0; d < Keys.Count; d++)
        {
            if (start - d >= 0 && ReferenceEquals(getPhoto(Keys[start - d]), photo)) return start - d;
            if (d > 0 && start + d < Keys.Count && ReferenceEquals(getPhoto(Keys[start + d]), photo)) return start + d;
        }
        return -1;
    }
}
