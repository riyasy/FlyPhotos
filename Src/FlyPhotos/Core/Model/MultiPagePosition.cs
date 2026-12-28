#nullable enable

namespace FlyPhotos.Core.Model;

/// <summary>
/// Which page of a multi-page photo (multi-page TIFF, multi-frame ICO) is on screen, and its pixel size.
/// <para><see cref="PhotoKey"/> tags the value with the photo it describes, so a value left over from the
/// previous photo can never be labelled against the new one, and renames never invalidate it.</para>
/// <para>Deliberately a class where <see cref="FileDisplayDetails"/> is a struct: this one is published
/// from the UI thread (CanvasController.CurrentPage) and may be read on any thread. Only the reference assignment is
/// atomic — a five-field struct could be read torn (new PhotoKey with a stale Index).</para>
/// </summary>
internal sealed record MultiPagePosition(int PhotoKey, int Index, int Count, int Width, int Height);
