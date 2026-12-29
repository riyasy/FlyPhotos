#nullable enable
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;

namespace FlyPhotos.Display.Sources;

/// <summary>Creates the active <see cref="IPhotoSource"/> for a window launch.</summary>
internal static class PhotoSourceFactory
{
    public static IPhotoSource Create(bool launchedExternally) =>
        AppConfig.Volatile.IsSecondaryInstance ? new SingleFileSource()
        : AppConfig.Settings.ListSource == ListSource.Folder ? new FolderSource()
        : new ExplorerSource(launchedExternally);
}
