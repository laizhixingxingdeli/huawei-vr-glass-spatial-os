using HvrGlass.UI;

namespace HvrGlass.Player
{
    /// <summary>
    /// 宿主契约：将 HvrCinemaPlayerController 从具体应用进程解耦，
    /// 既可由 vr-home 同进程原地热切挂载，也可由独立 vr-player.exe 薄壳直接运行。
    /// </summary>
    public interface IHvrCinemaPlayerHost
    {
        bool IsEmbeddedMode { get; }
        void OnCinemaRequestReturnHome();
        void OnCinemaRequestOpenBrowser(string optionalUrl = null);
        void OnCinemaRequestOpenDesktopMirror();
        void OnCinemaStatusNotice(HvrIconKind icon, string message, float durationSec = 2.6f);
    }
}
