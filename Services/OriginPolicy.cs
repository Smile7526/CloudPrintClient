using CloudPrintClient.Utils;
using CloudPrintClient.Models;

namespace CloudPrintClient.Services;

internal static class OriginPolicy
{
    private static bool AllowHttp(CloudServerConfig cfg) => cfg.IsIntranetDeployment;

    private static bool Safe(Uri uri, bool allowHttp) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttps || (allowHttp && uri.Scheme == Uri.UriSchemeHttp)) &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.Port > 0;

    internal static bool IsOrigin(string? value) => IsOrigin(value, allowHttp: false);

    internal static bool IsOrigin(string? value, bool allowHttp)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string text = value!;
        if (text.Any(char.IsWhiteSpace) || text.IndexOfAny(new[] { '\\', '@', '?', '#', '*' }) >= 0) return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !Safe(uri, allowHttp) || uri.AbsolutePath != "/") return false;
        return text.TrimEnd('/').IndexOf('/', uri.Scheme.Length + 3) < 0;
    }

    private static bool Matches(Uri a, Uri b) => a.Port == b.Port &&
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase);

    internal static bool SameOrigin(CloudServerConfig cfg, Uri target) =>
        Safe(target, AllowHttp(cfg)) && IsOrigin(cfg.HttpBaseUrl, AllowHttp(cfg)) &&
        Matches(new Uri(cfg.HttpBaseUrl), target);

    internal static string Bearer(CloudServerConfig cfg, Uri target, string token)
    {
        if (!SameOrigin(cfg, target) || token.Any(char.IsControl))
            throw new InvalidOperationException("Token 仅允许发送至配置的同源地址，请核对部署模式、协议、主机和端口。");
        return "Bearer " + token;
    }

    internal static void Authorize(CloudServerConfig cfg, HttpRequestMessage req)
    {
        if (!string.IsNullOrEmpty(cfg.Token))
            req.Headers.Add("Authorization", Bearer(cfg, req.RequestUri!, cfg.Token));
    }

    internal static Uri Resolve(CloudServerConfig cfg, string? value)
    {
        var raw = value?.Trim() ?? "";
        bool allowHttp = AllowHttp(cfg);
        if (raw.Length != 0 && !raw.Any(char.IsControl) && !raw.Contains("\\") &&
            !raw.StartsWith("//", StringComparison.Ordinal) && !raw.Contains("#") &&
            IsOrigin(cfg.HttpBaseUrl, allowHttp) && Uri.TryCreate(new Uri(cfg.HttpBaseUrl + "/"), raw, out var target) &&
            Safe(target, allowHttp) && (SameOrigin(cfg, target) ||
                (cfg.DownloadAllowedOrigins ?? Array.Empty<string>()).Any(o => IsOrigin(o, allowHttp) && Matches(new Uri(o), target))))
            return target;
        throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL,
            allowHttp ? "下载地址必须为同源路径或已授权的下载源（内网支持 HTTP/HTTPS）"
                : "下载地址必须为 HTTPS 同源路径或已授权的 HTTPS 源");
    }

    internal static void AuthorizeDownload(CloudServerConfig cfg, HttpRequestMessage req)
    {
        if (!SameOrigin(cfg, req.RequestUri!)) return;
        var extra = cfg.DownloadAuthHeader?.Trim() ?? "";
        int colon = extra.IndexOf(':');
        string name = colon > 0 ? extra.Substring(0, colon).Trim() : "Authorization";
        bool replace = extra.Length > 0 && name.Equals("Authorization", StringComparison.OrdinalIgnoreCase);
        if (!replace) Authorize(cfg, req);
        if (extra.Length == 0) return;
        if (extra.Any(char.IsControl) || (!replace && !name.StartsWith("X-", StringComparison.OrdinalIgnoreCase)))
            throw new PrintClientException(ErrorCode.FILE_DOWNLOAD_FAIL, "下载鉴权头仅支持 Authorization 或 X- 自定义头");
        req.Headers.Add(name, colon > 0 ? extra.Substring(colon + 1).Trim() : Bearer(cfg, req.RequestUri!, extra));
    }
}
