namespace VnTextRenderer.Core;

public interface IGameAdapter : IDisposable
{
    string Id { get; }
    string DisplayName { get; }
    string WindowClassName { get; }
    void SetInputBlocked(bool blocked) { }
    bool TryAttach(IntPtr gameHwnd, ProcessMemory memory, RenderSettings settings, out string error);
    void ApplySettings(RenderSettings settings);
    OverlayFrame? ReadFrame();
    void Detach();
}