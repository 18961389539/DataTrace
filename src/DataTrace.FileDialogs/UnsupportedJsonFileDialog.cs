using DataTrace.Domain.Enums;

namespace DataTrace.FileDialogs;

/// <summary>非 Windows 或无桌面环境的文件对话框兜底：提示用户直接填写本机路径。</summary>
public sealed class UnsupportedJsonFileDialog : IJsonFileDialog
{
    public Task<string?> PickAsync(string? currentPath, DataFileFormat format)
        => Task.FromException<string?>(new InvalidOperationException("打不开系统文件框，请直接填写路径。"));
}
