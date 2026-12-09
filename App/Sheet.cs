using Avalonia.Controls;

namespace EveSharper.Launcher;

public class Sheet : UserControl
{
    internal TaskCompletionSource<bool> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal virtual bool CanDismiss => true;
    internal void Close(bool accepted) => Result.TrySetResult(accepted);
}
