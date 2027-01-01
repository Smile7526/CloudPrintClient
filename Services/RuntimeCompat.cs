using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CloudPrintClient;

internal static class RuntimeCompat
{
    public static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(value, max));

#if NETFRAMEWORK
    public static string ProcessPath => System.Reflection.Assembly.GetEntryAssembly()!.Location;

    [DllImport("kernel32.dll", EntryPoint = "GetTickCount64")]
    private static extern ulong GetTickCount64();
    public static long UptimeMilliseconds => (long)GetTickCount64();

    public static byte[] Sha256(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(bytes);
    }

    public static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");

    public static Task<string> FileHashAsync(Stream stream) => Task.Run(() =>
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(stream));
    });
#else
    public static string? ProcessPath => Environment.ProcessPath;
    public static long UptimeMilliseconds => Environment.TickCount64;
    public static byte[] Sha256(byte[] bytes) => SHA256.HashData(bytes);
    public static string Hex(byte[] bytes) => Convert.ToHexString(bytes);
    public static async Task<string> FileHashAsync(Stream stream) =>
        Hex(await SHA256.HashDataAsync(stream).ConfigureAwait(false));
#endif
}
