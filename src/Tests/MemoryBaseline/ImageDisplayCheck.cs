using STranslate.Controls;
using STranslate.Core;
using STranslate.Plugin;
using STranslate.Services;
using STranslate.ViewModels;
using STranslate.Views;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Bitmap = System.Drawing.Bitmap;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    // 在独立桌面验证窗口生命周期，不把切换、复制和文件校验计入 E 场景。
    private static async Task VerifyImageDisplayAsync(Settings settings)
    {
        Console.WriteLine($"配置中的图像质量 {settings.ImageQuality}");
        settings.CopyAfterOcr = false;
        settings.IsOcrShowingAnnotated = settings.IsImTranShowingAnnotated = false;
        settings.ImageTranslateSourceLang = LangEnum.English;
        settings.ImageTranslateTargetLang = LangEnum.ChineseSimplified;
        var ocr = Get<OcrService>();
        var capture = new ImageRequestCheck();
        ocr.Services.First(s => s.IsEnabled).Plugin = capture;
        ocr.ImageTranslateOcrService!.Plugin = capture;
        OfflineServices.UseLocalPlugins([Get<TranslateService>().ImageTranslateService!]);

        foreach (var quality in new[] { ImageQuality.High, ImageQuality.Medium, ImageQuality.Low })
        {
            settings.ImageQuality = quality;
            capture.Formats.Clear();
            var expected = quality switch
            {
                ImageQuality.High => ImageFormat.Bmp,
                ImageQuality.Medium => ImageFormat.Png,
                _ => ImageFormat.Jpeg
            };
            var ocrWindow = new OcrWindow();
            await ShowAsync(ocrWindow);
            var reader = (OcrWindowViewModel)ocrWindow.DataContext;
            using (var image = CreateSample()) await reader.ExecuteCommand.ExecuteAsync(image);
            var firstOcr = VerifyAnnotation(reader, () => reader.DisplayImage, () => reader.SwitchImageCommand.Execute(null));
            await reader.ReExecuteCommand.ExecuteAsync(null);
            VerifyAnnotation(reader, () => reader.DisplayImage, () => reader.SwitchImageCommand.Execute(null), firstOcr);
            if (reader.Result != "Train" || reader.DisplayImage is not { IsFrozen: true })
                throw new InvalidDataException("OCR 重试失败");
            ocrWindow.Close();

            var source = new ImageTranslateCompactWindow();
            source.PlaceForCapture(null, new System.Drawing.Size(320, 180));
            await ShowAsync(source);
            var vm = (ImageTranslateWindowViewModel)source.DataContext;
            using (var image = CreateSample()) await vm.ExecuteCommand.ExecuteAsync(image);
            var firstTranslation = VerifyAnnotation(vm, () => vm.DisplayImage, () => vm.SwitchImageCommand.Execute(null));
            await vm.ReExecuteCommand.ExecuteAsync(null);
            VerifyAnnotation(vm, () => vm.DisplayImage, () => vm.SwitchImageCommand.Execute(null), firstTranslation);
            if (!vm.CanPin || vm.DisplayImage is not { IsFrozen: true } display || display is BitmapImage ||
                !capture.Formats.SequenceEqual(Enumerable.Repeat(expected.Guid, 4)))
                throw new InvalidDataException($"显示图或插件请求格式错误 {quality}");

            ((IconButton)source.FindName("PART_PinButton")).Command!.Execute(null);
            await Idle();
            var pin = Application.Current.Windows.OfType<PinnedImageTranslateWindow>().Single();
            var zoom = (ImageZoom)pin.FindName("PART_ImageZoom");
            // 读取与“复制全文”命令相同的文本，不改动实际剪贴板。
            var copy = typeof(ImageZoom).GetMethod("GetFullText", BindingFlags.NonPublic | BindingFlags.Instance)!
                .CreateDelegate<Func<string>>(zoom);
            if (source.IsVisible || !ReferenceEquals(zoom.Source, display) || zoom.OverlayDocument is null ||
                copy() != "列车时刻表") throw new InvalidDataException("贴图译文错误");
            pin.SwitchImageCommand.Execute(null);
            if (!ReferenceEquals(zoom.Source, display) || zoom.OverlayDocument != null || copy() != "Train")
                throw new InvalidDataException("贴图原文错误");
            pin.SwitchImageCommand.Execute(null);
            if (copy() != "列车时刻表") throw new InvalidDataException("切回译文失败");
            var viewbox = (Viewbox)zoom.Template.FindName("PART_Viewbox", zoom);
            zoom.ResetActualSize();
            var scale = Math.Min(viewbox.ActualWidth / display.PixelWidth, viewbox.ActualHeight / display.PixelHeight);
            if (scale <= 0 || Math.Abs(zoom.ZoomRatio * scale - 1) > 0.001)
                throw new InvalidDataException("实际大小未按图像像素计算");
            pin.Close();
            Console.WriteLine($"{quality} 两个窗口首次及重试请求均为 {expected}，标注图按需生成、复用与重置、关闭源窗口后贴图切换及复制内容通过。");
        }

        static Bitmap CreateSample()
        {
            var image = new Bitmap(320, 180);
            image.SetResolution(144, 120);
            using var graphics = System.Drawing.Graphics.FromImage(image);
            graphics.Clear(System.Drawing.Color.LightBlue);
            return image;
        }
    }

    private static BitmapSource VerifyAnnotation(object model, Func<BitmapSource?> display, Action toggle,
        BitmapSource? previous = null)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var annotation = model.GetType().GetField("_annotation", flags)?.GetValue(model)
            ?? throw new InvalidDataException("识别框未保留");
        var cache = annotation.GetType().GetProperty("RenderedImage", flags)
            ?? throw new InvalidDataException("缺少标注图缓存");
        var source = display();
        if (source == null || cache.GetValue(annotation) != null)
            throw new InvalidDataException("首次切换前不应生成标注图");
        toggle();
        if (display() is not { IsFrozen: true } image || image == source || image == previous ||
            image != cache.GetValue(annotation) || image.PixelWidth != 320 || image.PixelHeight != 180)
            throw new InvalidDataException("标注图未按当前识别结果生成");
        toggle();
        if (display() != source) throw new InvalidDataException("未还原源图");
        toggle();
        if (display() != image) throw new InvalidDataException("重复切换未复用标注图");
        toggle();
        return image;
    }

    private sealed class ImageRequestCheck : IOcrPlugin
    {
        public List<Guid> Formats { get; } = [];
        public IEnumerable<LangEnum> SupportedLanguages => [LangEnum.Auto, LangEnum.English];
        public bool SupportBoxPoints() => true;
        public void Init(IPluginContext context) { }
        public Control GetSettingUI() => throw new NotSupportedException();
        public void Dispose() { }

        public Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken)
        {
            using var stream = new MemoryStream(request.ImageData, writable: false);
            using var image = new Bitmap(stream);
            if (image.Width != 320 || image.Height != 180 || request.PixelWidth != 320 || request.PixelHeight != 180)
                throw new InvalidDataException("图像尺寸错误");
            Formats.Add(image.RawFormat.Guid);
            return Task.FromResult(new OcrResult
            {
                OcrContents = [new() { Text = "Train", BoxPoints = [new(10, 10), new(220, 10), new(220, 60), new(10, 60)] }]
            });
        }
    }
}
