namespace Experience;

// Fixed below media/mats and above the background mask. Opacity describes black,
// so fade-out increases it and fade-in decreases it. Completion means presented.
internal sealed class BackgroundFadeLayer(GraphicsResources graphics, Func<long>? clock = null) : IDisposable
{
    private readonly MaskLayer _quad = new(graphics);
    private readonly ScreenOpacityFade _opacity = new(clock, initial: 0);
    private TaskCompletionSource? _completion;
    private double _target, _drawn;
    // Keep rendering until the terminal opacity has actually been presented.
    // The fade clock can expire between Draw and the next scheduler check.
    internal bool Animating => _completion?.Task.IsCompleted == false;
    internal double Opacity => _opacity.Value;
    internal Task Start(bool fadeOut, double seconds)
    {
        _completion?.TrySetCanceled();
        _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _target = fadeOut ? 1 : 0;
        _opacity.Start(_target, Math.Abs(_opacity.Value - _target) < .000001 ? 0 : seconds);
        return _completion.Task;
    }
    internal void Draw()
    {
        _drawn = _opacity.Value;
        if (_drawn > 0) _quad.Draw(new(), opacity: _drawn);
    }
    internal void Presented()
    {
        if (Math.Abs(_drawn - _target) < .000001) _completion?.TrySetResult();
    }
    public void Dispose() { _completion?.TrySetCanceled(); _quad.Dispose(); }
}
