#nullable enable
using System;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.State;

namespace FlyPhotos.Display.Sources;

/// <summary>
/// Single-photo source used by secondary instances: no folder scan, no background caching, no mutations.
/// </summary>
internal sealed class SingleFileSource : IPhotoSource
{
    public PhotoSourceCapabilities Capabilities => PhotoSourceCapabilities.None;

    public bool CanSwitchSibling => false;

    public event Action<SourceChange>? Changed
    {
        add { }
        remove { }
    }

    public SourceListing ListInitial(string selectedPath) => new(new[] { selectedPath }, 0);

    public Task<ListChangeBatch?> ResolveChangeAsync(SourceChange change, string? keepName) =>
        Task.FromResult<ListChangeBatch?>(null);

    public ListChangeBatch OnItemRenamed(string oldPath, string newPath) =>
        ListChangeBatch.Rename(oldPath, newPath);

    public Task<SiblingSwitch?> SwitchSiblingAsync(NavDirection direction) =>
        Task.FromResult<SiblingSwitch?>(null);

    public void Dispose() { }
}
