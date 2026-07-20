using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace StellarisAIBridge.App.Services;

public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0x5341;
    private IntPtr _handle;
    private HwndSource? _source;
    public event EventHandler? Pressed;
    public int LastError { get; private set; }

    public bool Attach(IntPtr handle, string gesture)
    {
        Detach();
        LastError = 0;
        if (!TryParse(gesture, out var modifiers, out var key)) return false;
        if (!RegisterHotKey(handle, HotkeyId, modifiers, key))
        {
            LastError = Marshal.GetLastWin32Error();
            return false;
        }
        _handle = handle;
        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WindowProc);
        return _source is not null;
    }

    public void Detach()
    {
        if (_handle != IntPtr.Zero) UnregisterHotKey(_handle, HotkeyId);
        _source?.RemoveHook(WindowProc);
        _source = null;
        _handle = IntPtr.Zero;
    }

    public void Dispose() => Detach();

    public bool Update(string gesture)
    {
        return _handle != IntPtr.Zero && Attach(_handle, gesture);
    }

    public static bool IsValidGesture(string gesture) => TryParse(gesture, out _, out _);

    private IntPtr WindowProc(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            Pressed?.Invoke(this, EventArgs.Empty);
        }
        return IntPtr.Zero;
    }

    private static bool TryParse(string gesture, out uint modifiers, out uint key)
    {
        modifiers = 0;
        key = 0;
        foreach (var part in gesture.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("Control", StringComparison.OrdinalIgnoreCase)) modifiers |= 0x0002;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase)) modifiers |= 0x0004;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase)) modifiers |= 0x0001;
            else if (part.Length == 1 && char.IsLetter(part[0]) && key == 0) key = char.ToUpperInvariant(part[0]);
            else return false;
        }
        return key != 0 && modifiers != 0;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr handle, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr handle, int id);
}
