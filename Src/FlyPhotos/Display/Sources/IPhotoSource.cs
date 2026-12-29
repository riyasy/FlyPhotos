#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.State;

namespace FlyPhotos.Display.Sources;

/// <summary>Collection-level capabilities exposed by an <see cref="IPhotoSource"/>.</summary>
[Flags]
internal enum PhotoSourceCapabilities
{
    None = 0,
    MultiItem = 1 << 0,
    BackgroundCaching = 1 << 1,
    AllowModify = 1 << 2,
}

/// <summary>Initial listing returned on the startup STA thread.</summary>
internal readonly record struct SourceListing(IReadOnlyList<string> Files, int SelectedPosition);

/// <summary>Opaque change notification raised on a thread-pool thread and resolved on the UI thread.</summary>
internal abstract record SourceChange;

/// <summary>Result of switching to a sibling collection.</summary>
internal sealed record SiblingSwitch(string DisplayName, ListChangeBatch Batch);

/// <summary>
/// Supplies a viewer's photo list, keeps it current, and handles source-specific ordering and sibling navigation.
/// Constructors run on the UI thread with no I/O; <see cref="ListInitial"/> runs once on the STA startup thread.
/// </summary>
internal interface IPhotoSource : IDisposable
{
    PhotoSourceCapabilities Capabilities { get; }

    /// <summary>Whether sibling switching is currently available (false when unsupported, unwatched, or disposed).</summary>
    bool CanSwitchSibling { get; }

    /// <summary>Raised on a thread-pool thread when external changes are observed.</summary>
    event Action<SourceChange>? Changed;

    /// <summary>STA startup thread, called once. Returns the ordered list and the opened photo's index.</summary>
    SourceListing ListInitial(string selectedPath);

    /// <summary>UI thread (inside <c>_listChangeGate</c>). Resolves a queued change, or null if stale or disposed.</summary>
    Task<ListChangeBatch?> ResolveChangeAsync(SourceChange change, string? keepName);

    /// <summary>UI thread (inside <c>_listChangeGate</c>). Returns the batch for a rename made inside Fly.</summary>
    ListChangeBatch OnItemRenamed(string oldPath, string newPath);

    /// <summary>UI thread (inside <c>_listChangeGate</c>). Switches to the adjacent sibling collection, or null.</summary>
    Task<SiblingSwitch?> SwitchSiblingAsync(NavDirection direction);
}
