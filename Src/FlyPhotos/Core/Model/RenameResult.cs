#nullable enable
namespace FlyPhotos.Core.Model;

internal class RenameResult(bool success, string failMessage = "", bool aborted = false)
{
    public bool Success { get; } = success;
    public string FailMessage { get; } = failMessage;
    public bool Aborted { get; } = aborted;
}
