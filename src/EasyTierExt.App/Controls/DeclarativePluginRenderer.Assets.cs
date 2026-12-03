using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 图片字段的统一加载：值可以是 base64，也可以是 <c>asset:&lt;id&gt;</c>（<see cref="PluginAssetStore"/>，插件用 <c>ui.putAssets</c> 上传）。
/// 资源引用会绑定到图片控件，资源被重新上传时自动刷新；连续加载时只显示最后一次请求的图片。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    private static readonly ConditionalWeakTable<Image, object> ImageRequests = new();

    /// <summary>解码图片来源（base64 或资源引用）；无法解码时为 null。</summary>
    internal static Task<Bitmap?> LoadImageSourceAsync(string pluginId, string source, int decodeWidth)
    {
        if (UiAssetRef.TryParse(source, out var assetId)) return PluginAssetStore.Shared.LoadAsync(pluginId, assetId, decodeWidth);
        return Task.Run(() =>
        {
            try
            {
                return (Bitmap?)DecodeBitmap(source, decodeWidth > 0 ? decodeWidth : null);
            }
            catch
            {
                return null;
            }
        });
    }

    /// <summary>
    /// 把图片来源加载到 <paramref name="image"/>，成功后调用 <paramref name="onLoaded"/>（界面线程）。
    /// 资源已解码缓存时同步显示，不闪烁。
    /// </summary>
    private static void LoadImageInto(string pluginId, string source, int decodeWidth, Image image, Action<Bitmap>? onLoaded = null, bool bind = true)
    {
        var token = new object();
        ImageRequests.AddOrUpdate(image, token);
        if (bind && UiAssetRef.TryParse(source, out var assetId))
        {
            PluginAssetStore.Shared.Bind(pluginId, assetId, image, () => LoadImageInto(pluginId, source, decodeWidth, image, onLoaded, bind: false));
        }

        void Apply(Bitmap? bmp)
        {
            if (bmp is null) return;
            if (!ImageRequests.TryGetValue(image, out var current) || !ReferenceEquals(current, token)) return;
            image.Source = bmp;
            onLoaded?.Invoke(bmp);
        }

        var task = LoadImageSourceAsync(pluginId, source, decodeWidth);
        if (task.IsCompleted)
        {
            Apply(task.IsCompletedSuccessfully ? task.Result : null);
            return;
        }
        task.ContinueWith(t =>
        {
            var bmp = t.IsCompletedSuccessfully ? t.Result : null;
            Dispatcher.UIThread.Post(() => Apply(bmp));
        }, TaskScheduler.Default);
    }
}
