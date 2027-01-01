using System.Runtime.InteropServices;

namespace CloudPrintClient.Services;

/**加载部署目录pdfium*/
internal static class PdfiumNative
{
    private static readonly object Gate = new();
    private static IntPtr _module;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string fileName);

    public static void EnsureLoaded()
    {
        if (!VerifyAvailable())
            throw new DllNotFoundException("无法加载 x64 pdfium.dll，请检查客户端安装目录和运行库。");
    }

    public static bool VerifyAvailable()
    {
        lock (Gate)
        {
            if (_module != IntPtr.Zero) return true;
            foreach (var relative in new[] { "pdfium.dll", @"x64\pdfium.dll", @"runtimes\win-x64\native\pdfium.dll" })
            {
                string path = Path.Combine(AppContext.BaseDirectory, relative);
                if (File.Exists(path) && (_module = LoadLibrary(path)) != IntPtr.Zero) return true;
            }
            return false;
        }
    }
}
