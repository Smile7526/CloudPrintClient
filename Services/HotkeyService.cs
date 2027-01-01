using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace CloudPrintClient.Services;

/**全局热键唤起窗口*/
public class HotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0xB001;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const uint MOD_ALT = 0x1;
    private const uint MOD_CONTROL = 0x2;
    private const uint MOD_SHIFT = 0x4;
    private const uint MOD_WIN = 0x8;

    public event Action? HotkeyPressed;
    /**已注册热键描述*/
    public string RegisteredKey { get; private set; } = "";
    private bool _registered;
    private HwndSource? _source;

    /**注册全局热键*/
    public bool Register(string? hotkeyText)
    {
        Unregister();

        string text = string.IsNullOrWhiteSpace(hotkeyText) ? "Ctrl+Alt+P" : hotkeyText!.Trim();
        if (!TryParse(text, out uint modifiers, out uint vk))
        {
            Log.Warn("Hotkey", $"热键配置格式非法: {text}（应为 Ctrl+Alt+P 风格），回退默认 Ctrl+Alt+P");
            text = "Ctrl+Alt+P";
            TryParse(text, out modifiers, out vk);
        }

        _source = new HwndSource(0, 0, 0, 0, 0, "CloudPrintHotkey", IntPtr.Zero);
        _source.AddHook(WndProc);

        _registered = RegisterHotKey(_source.Handle, HOTKEY_ID, modifiers, vk);
        if (_registered)
        {
            RegisteredKey = text;
            Log.Info("Hotkey", $"全局热键 {text} 注册成功");
        }
        else
        {
            RegisteredKey = "";
            Log.Warn("Hotkey", $"全局热键 {text} 注册失败（可能已被其他程序占用，可在配置中修改热键）");
        }
        return _registered;
    }

    /**解析热键字符串*/
    private static bool TryParse(string text, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        var parts = text.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        if (parts.Length == 0) return false;

        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL": modifiers |= MOD_CONTROL; break;
                case "ALT": modifiers |= MOD_ALT; break;
                case "SHIFT": modifiers |= MOD_SHIFT; break;
                case "WIN" or "META": modifiers |= MOD_WIN; break;
                default:
                    if (vk != 0) return false; /**只允许一个主键*/
                    if (!TryParseKey(part, out vk)) return false;
                    break;
            }
        }
        return vk != 0 && modifiers != 0; /**需修饰键和主键*/
    }

    private static bool TryParseKey(string key, out uint vk)
    {
        vk = 0;
        if (key.Length == 1)
        {
            char c = char.ToUpperInvariant(key[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') { vk = (uint)c; return true; }
            return false;
        }
        if (key.StartsWith("F", StringComparison.Ordinal) && key.Length <= 3 && int.TryParse(key.Substring(1), out int f) && f is >= 1 and <= 12)
        {
            vk = (uint)(0x70 + (f - 1)); /**F1虚拟键码值*/
            return true;
        }
        return false;
    }

    private void Unregister()
    {
        if (_registered && _source != null)
        {
            UnregisterHotKey(_source.Handle, HOTKEY_ID);
            _registered = false;
            RegisteredKey = "";
        }
        _source?.Dispose();
        _source = null;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            HotkeyPressed?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Unregister();
        GC.SuppressFinalize(this);
    }
}
