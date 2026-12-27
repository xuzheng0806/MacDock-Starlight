using Microsoft.Web.WebView2.Core;

namespace MacDock;

/// <summary>全应用共享单个 CoreWebView2Environment，合并同源渲染进程以大幅降低内存与 GPU 开销。</summary>
internal static class WebViewEnv
{
    private static Task<CoreWebView2Environment>? _shared;
    private static readonly object Gate = new();

    public static Task<CoreWebView2Environment> GetAsync(string dataDir)
    {
        lock (Gate)
        {
            if (_shared != null && !_shared.IsFaulted && !_shared.IsCanceled)
                return _shared;
            string userData = Path.Combine(dataDir, "WebView2");
            Directory.CreateDirectory(userData);
            var opts = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = "--process-per-site --renderer-process-limit=2"
            };
            _shared = CoreWebView2Environment.CreateAsync(null, userData, opts);
            return _shared;
        }
    }
}
