namespace FlyPhotos.Core.Model;

internal class DeleteResult(bool deleteSuccess, bool isLastPhoto, string failMessage = "", bool aborted = false)
{
    public bool DeleteSuccess { get; } = deleteSuccess;
    public bool IsLastPhoto { get; } = isLastPhoto;
    public string FailMessage { get; } = failMessage;
    public bool Aborted { get; } = aborted;
}
