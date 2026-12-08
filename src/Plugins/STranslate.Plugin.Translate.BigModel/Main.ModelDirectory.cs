using System.Text;

namespace STranslate.Plugin.Translate.BigModel;

public partial class Main
{
    internal Options CreateOptions(string? key) => new()
    {
        Headers = new() { ["Authorization"] = "Bearer " + CreateToken(key) }
    };

    private string CreateToken(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            key = Encoding.UTF8.GetString(Convert.FromBase64String(GetFallbackKey()));
        return BigModelAuthenication.GenerateToken(key);
    }

    internal string? GetDirectoryToken()
    {
        if (string.IsNullOrWhiteSpace(Settings.ApiKey) &&
            (!Uri.TryCreate(Settings.Url, UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Authority) != "https://open.bigmodel.cn"))
            return null;
        return CreateToken(Settings.ApiKey);
    }
}
