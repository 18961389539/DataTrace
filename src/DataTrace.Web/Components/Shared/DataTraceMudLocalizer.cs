using DataTrace.Globalization;
using Microsoft.Extensions.Localization;
using MudBlazor;

namespace DataTrace.Web.Components.Shared;

/// <summary>为 MudBlazor 的通用控件提供中文可访问名称与日历导航文本。</summary>
public sealed class DataTraceMudLocalizer : MudLocalizer
{
    public override LocalizedString this[string key]
        => AccessibilityLabels.MudTranslations.TryGetValue(key, out var value)
            ? new LocalizedString(key, value, resourceNotFound: false)
            : base[key];
}
