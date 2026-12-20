using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.FileDialogs;

public static class FileDialogsServiceCollectionExtensions
{
    /// <summary>
    /// 按当前操作系统注册文件对话框适配器：Windows 使用系统通用对话框，其它平台返回可提示的兜底实现。
    /// </summary>
    public static IServiceCollection AddDataTraceFileDialogs(
        this IServiceCollection services,
        string? uploadSafeRoot = null,
        JsonUploadOptions? uploadOptions = null)
    {
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IJsonFileDialog, WindowsJsonFileDialog>();
        }
        else
        {
            services.AddSingleton<IJsonFileDialog, UnsupportedJsonFileDialog>();
        }

        if (!string.IsNullOrWhiteSpace(uploadSafeRoot))
        {
            services.AddSingleton(new JsonUploadService(uploadSafeRoot, uploadOptions));
        }

        return services;
    }
}
