using System.Management;
using System.Security.Cryptography;
using System.Text;

namespace CloudPrintClient.Services;

/**DPAPI加密与配置HMAC签名*/
public static class SecurityHelper
{
    private const string DpapiPrefix = "DPAPI:";

    /**DPAPI加密，失败拒绝保存*/
    public static string EncryptValue(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            var bytes = Encoding.UTF8.GetBytes(plain);
            var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            return DpapiPrefix + Convert.ToBase64String(encrypted);
        }
        catch (Exception ex)
        {
            Log.Warn("Security", $"DPAPI 加密失败，拒绝明文存储: {ex.Message}");
            throw;
        }
    }

    /**DPAPI解密，旧明文透传兼容*/
    public static string DecryptValue(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return stored;
        try
        {
            var bytes = Convert.FromBase64String(stored.Substring(DpapiPrefix.Length));
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex)
        {
            Log.Warn("Security", $"DPAPI 解密失败: {ex.Message}");
            return "";
        }
    }

    /**指纹WMI读取失败回退机器名*/
    public static string GetMachineFingerprint()
    {
        lock (_fingerprintLock)
        {
            return _cachedFingerprint ??= ReadMachineFingerprint();
        }
    }

    private static string? _cachedFingerprint;
    private static readonly object _fingerprintLock = new();

    private static string ReadMachineFingerprint()
    {
        try
        {
            string cpuId = "";
            using (var searcher = new ManagementObjectSearcher("SELECT ProcessorId FROM Win32_Processor"))
                foreach (var o in searcher.Get()) { cpuId = o["ProcessorId"]?.ToString() ?? ""; break; }

            string boardId = "";
            using (var searcher = new ManagementObjectSearcher("SELECT SerialNumber FROM Win32_BaseBoard"))
                foreach (var o in searcher.Get()) { boardId = o["SerialNumber"]?.ToString() ?? ""; break; }

            var fp = $"{cpuId}|{boardId}";
            if (string.IsNullOrWhiteSpace(fp.Replace("|", ""))) fp = Environment.MachineName;
            return fp;
        }
        catch
        {
            return Environment.MachineName;
        }
    }

    /**上报指纹摘要，保护硬件隐私*/
    public static string FingerprintDigest()
    {
        try
        {
            var hash = RuntimeCompat.Sha256(Encoding.UTF8.GetBytes(GetMachineFingerprint()));
            return RuntimeCompat.Hex(hash).Substring(0, 16);
        }
        catch { return "unavailable"; }
    }

    /**派生HMAC配置签名密钥*/
    private static byte[] DeriveKey(string clientId)
    {
        var material = Encoding.UTF8.GetBytes(clientId + "|" + GetMachineFingerprint());
        return RuntimeCompat.Sha256(material);
    }

    public static string ComputeSignature(string content, string clientId)
    {
        using var hmac = new HMACSHA256(DeriveKey(clientId));
        var sig = hmac.ComputeHash(Encoding.UTF8.GetBytes(content));
        return RuntimeCompat.Hex(sig);
    }

    public static bool VerifySignature(string content, string clientId, string signatureHex)
    {
        if (string.IsNullOrWhiteSpace(signatureHex)) return false;
        return string.Equals(ComputeSignature(content, clientId), signatureHex, StringComparison.OrdinalIgnoreCase);
    }
}
