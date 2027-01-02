using STranslate.Plugin;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using GoogleOcr = STranslate.Plugin.Ocr.Google;
using ServiceProxy = STranslate.Tests.OpenAIModelDiscoveryTests.ServiceProxy;

namespace STranslate.Tests;

internal static class GoogleOcrFixture
{
    internal const string ApiKey = "local-ocr-fixture-key+/&=";

    internal const int FourMiB = 4 * 1024 * 1024;

    // 像素使用固定的非重复数据，便于发现传输时的块错序。补齐文件末尾以覆盖 Base64 尾部填充。
    internal static byte[] CreateFourMiBImage()
    {
        var bytes = new byte[FourMiB];
        using var bitmap = new Bitmap(1024, 1023, PixelFormat.Format32bppArgb);
        using var stream = new MemoryStream(bytes);
        bitmap.Save(stream, ImageFormat.Bmp);
        int offset = BitConverter.ToInt32(bytes, 10);
        new Random(63).NextBytes(bytes.AsSpan(offset, bitmap.Width * bitmap.Height * 4));
        BitConverter.TryWriteBytes(bytes.AsSpan(2), bytes.Length);
        return bytes;
    }

    internal static GoogleOcr.Main CreatePlugin(IHttpService http, string url = "http://127.0.0.1/")
    {
        var context = DispatchProxy.Create<IPluginContext, ServiceProxy>();
        ((ServiceProxy)(object)context).Handler = (method, _) => method.Name switch
        {
            "get_HttpService" => http,
            nameof(IPluginContext.LoadSettingStorage) => new GoogleOcr.Settings { Url = url, ApiKey = ApiKey },
            _ => throw new NotSupportedException(method.Name)
        };
        var plugin = new GoogleOcr.Main();
        plugin.Init(context);
        return plugin;
    }
}
