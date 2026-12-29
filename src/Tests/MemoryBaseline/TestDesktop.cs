using STranslate.Core;
using STranslate.ViewModels;
using STranslate.Views;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace MemoryBaseline;

internal static class TestDesktop
{
    private const int HotkeyId = 1;
    private const int WmHotkey = 0x0312;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hwnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(nint hwnd, int msg, nint wParam, nint lParam);

    // 入口线程可能已有隐式窗口。在新 STA 线程创建任何 HWND 前绑定独立桌面。
    // 不切换用户当前桌面，句柄随本轮检查进程退出释放。
    public static bool Run(Func<bool> run)
    {
        var result = new TaskCompletionSource<bool>();
        var thread = new Thread(() =>
        {
            try
            {
                var desktop = CreateDesktop($"STranslate-{Guid.NewGuid():N}", 0, 0, 0, 0x00c7, 0);
                if (desktop == 0 || !SetThreadDesktop(desktop)) throw new Win32Exception();
                result.SetResult(run());
            }
            catch (Exception e)
            {
                result.SetException(e);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.GetAwaiter().GetResult();
    }

    public static async Task ToggleAsync(MainWindow window, string shortcut)
    {
        var key = new HotkeyModel(shortcut);
        var modifiers = (uint)key.ModifierKeys;
        var vk = (uint)KeyInterop.VirtualKeyFromKey(key.CharKey);
        var hwnd = new WindowInteropHelper(window).Handle;
        var source = HwndSource.FromHwnd(hwnd)!;
        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Rendered(object? sender, EventArgs args)
        {
            if (window.IsVisible) frame.TrySetResult();
        }
        nint Dispatch(nint handle, int message, nint id, nint data, ref bool handled)
        {
            if (message == WmHotkey && id == HotkeyId)
            {
                handled = true;
                CompositionTarget.Rendering += Rendered;
                ((MainWindowViewModel)window.DataContext).ToggleAppCommand.Execute(null);
            }
            return 0;
        }

        if (!RegisterHotKey(hwnd, HotkeyId, modifiers, vk)) throw new Win32Exception();
        source.AddHook(Dispatch);
        try
        {
            // 只向本进程主窗口投递热键消息，不注入键盘输入。
            if (!PostMessage(hwnd, WmHotkey, HotkeyId, (nint)(modifiers | (vk << 16)))) throw new Win32Exception();
            await frame.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            CompositionTarget.Rendering -= Rendered;
            source.RemoveHook(Dispatch);
            UnregisterHotKey(hwnd, HotkeyId);
        }
    }
}
