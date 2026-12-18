using DataTrace.Domain.Enums;

namespace DataTrace.FileDialogs;

/// <summary>弹出本机的「打开文件」对话框，把选中的数据文件路径交回页面。</summary>
public interface IJsonFileDialog
{
    /// <summary>用户取消时返回 null。对话框打不开时抛出 <see cref="InvalidOperationException"/>。</summary>
    Task<string?> PickAsync(string? currentPath, DataFileFormat format);
}
